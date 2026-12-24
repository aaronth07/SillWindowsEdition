using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sill.Windows.Host;
using Sill.Windows.Networking;

namespace Sill.Windows.UiTests;

public sealed partial class TestApplication
{
    private static async Task CheckRecordingNoticeAsync(string output)
    {
        Directory.CreateDirectory(output);
        using var identity = HostIdentity.CreateEphemeral();
        using var pairing = new PairingManager(identity, null, "Test host");
        await using var host = new StreamHost("Test host", "", true,
            () => identity.CreateSignedHostInfo("Test host", 7455));
        var window = new HostWindow(host, pairing, 7455, true, null, () => { }, 0, () => (false, null));
        try
        {
            var notice = GetPrivateField<InfoBar>(window, "recordingNotice");
            var status = GetPrivateField<TextBlock>(window, "status");
            var pause = GetPrivateField<Button>(window, "pause");
            if (notice.IsOpen) throw new InvalidOperationException("Recording notice was open at startup.");

            host.SetSharingPaused(true);
            InvokePrivate(window, "RefreshStatus");
            string pausedStatus = status.Text;
            object pausedAction = pause.Content;
            if (!host.SharingPaused || !pausedStatus.Contains("paused", StringComparison.OrdinalIgnoreCase) ||
                !Equals(pausedAction, "Resume sharing"))
                throw new InvalidOperationException("The host did not show its paused state.");

            SetRecordingNotice(window, "Tablet A");
            AssertRecordingNotice(notice, "Tablet A");
            InvokePrivate(window, "RefreshStatus");
            if (notice.IsOpen) throw new InvalidOperationException("Refreshing the empty host state did not clear the recording notice.");
            AssertPausedState(host, status, pause, pausedStatus, pausedAction);

            SetRecordingNotice(window, "Tablet A", "Laptop B");
            AssertRecordingNotice(notice, "Tablet A", "Laptop B");
            ((Grid)window.Content).RequestedTheme = ElementTheme.Dark;
            await RenderAsync((Grid)window.Content, 760, 615, Path.Combine(output, "host-recording-notice.png"));
            SetRecordingNotice(window, "Laptop B");
            AssertRecordingNotice(notice, "Laptop B");
            if (notice.Message.Contains("Tablet A", StringComparison.Ordinal))
                throw new InvalidOperationException("The recording notice retained a previous recorder.");

            SetRecordingNotice(window);
            if (notice.IsOpen) throw new InvalidOperationException("The recording notice stayed open after recording stopped.");
            InvokePrivate(window, "RefreshStatus");
            if (notice.IsOpen) throw new InvalidOperationException("Refreshing host state reopened the cleared recording notice.");
            AssertPausedState(host, status, pause, pausedStatus, pausedAction);
            if (window.AppWindow.IsVisible) throw new InvalidOperationException("The recording notice test exposed its host window.");
            Console.WriteLine("PASS hidden host recording notice, recorder changes, clearing, and paused status.");
        }
        finally { window.PrepareToQuit(); window.Close(); }
    }

    private static void SetRecordingNotice(HostWindow window, params string[] names) =>
        InvokePrivate(window, "UpdateRecordingNotice", (object)names);

    private static void AssertRecordingNotice(InfoBar notice, params string[] names)
    {
        if (!notice.IsOpen || names.Any(name => !notice.Message.Contains(name, StringComparison.Ordinal)))
            throw new InvalidOperationException("The recording notice did not show the active recorder names.");
    }

    private static void AssertPausedState(StreamHost host, TextBlock status, Button pause, string text, object action)
    {
        if (!host.SharingPaused || status.Text != text || !Equals(pause.Content, action))
            throw new InvalidOperationException("A recording notice update changed the paused host status.");
    }
}
