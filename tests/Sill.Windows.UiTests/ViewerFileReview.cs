using System.Threading.Channels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Viewer;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage;

namespace Sill.Windows.UiTests;

public sealed partial class TestApplication
{
    private static async Task CheckViewerFilesAsync(string output, string state)
    {
        Directory.CreateDirectory(output);
        string fixture = Path.Combine(state, "fixture.txt");
        await File.WriteAllTextAsync(fixture, "synthetic fixture");
        var storage = await StorageFile.GetFileFromPathAsync(fixture);
        var package = new DataPackage();
        package.SetStorageItems(new IStorageItem[] { storage });
        var view = package.GetView();
        if (!view.Contains(StandardDataFormats.StorageItems)) throw new InvalidOperationException("Storage-item drag format was not present.");
        var items = await view.GetStorageItemsAsync();
        if (items.Count != 1 || items[0] is not StorageFile file || file.Path != fixture)
            throw new InvalidOperationException("Storage-item drag did not preserve the selected file.");
        bool requested = false;
        var deferredPackage = new DataPackage();
        using var deferred = new DeferredStorageItems(CancellationToken.None, _ =>
        {
            requested = true;
            return Task.FromResult<IReadOnlyList<string>>([fixture]);
        });
        deferred.Attach(deferredPackage);
        var deferredView = deferredPackage.GetView();
        if (requested || !deferredView.Contains(StandardDataFormats.StorageItems))
            throw new InvalidOperationException("Deferred storage was requested before the target needed it.");
        var deferredItems = await deferredView.GetStorageItemsAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        if (!requested || deferredItems.Count != 1 || deferredItems[0].Path != fixture)
            throw new InvalidOperationException("Deferred storage did not return the verified file.");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelPackage = new DataPackage();
        using var cancelProvider = new DeferredStorageItems(CancellationToken.None, async token =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { canceled.TrySetResult(); throw; }
            return Array.Empty<string>();
        });
        cancelProvider.Attach(cancelPackage);
        var pending = cancelPackage.GetView().GetStorageItemsAsync().AsTask();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancelProvider.Cancel();
        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try { if ((await pending.WaitAsync(TimeSpan.FromSeconds(5))).Count != 0) throw new InvalidOperationException("Canceled drag supplied files."); }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or OperationCanceledException) { }
        var failureReported = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failedPackage = new DataPackage();
        using var failedProvider = new DeferredStorageItems(CancellationToken.None,
            _ => Task.FromException<IReadOnlyList<string>>(new IOException("Synthetic failure.")), error => failureReported.TrySetResult(error));
        failedProvider.Attach(failedPackage);
        try
        {
            if ((await failedPackage.GetView().GetStorageItemsAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Count != 0)
                throw new InvalidOperationException("Failed drag supplied files.");
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or OperationCanceledException) { }
        if (await failureReported.Task.WaitAsync(TimeSpan.FromSeconds(5)) is not IOException)
            throw new InvalidOperationException("Deferred drag did not report its failure.");
        var text = new DataPackage();
        text.SetText("synthetic text");
        if (text.GetView().Contains(StandardDataFormats.StorageItems)) throw new InvalidOperationException("Text was treated as storage items.");

        using var identity = HostIdentity.CreateEphemeral();
        using var session = new CancellationTokenSource();
        var viewer = new ViewerWindow(new ViewerClient(identity, Path.Combine(state, "hosts.dpapi"), ""), false, state);
        var outbound = Channel.CreateUnbounded<WireMessage>();
        var exchange = new ViewerFileSession(Path.Combine(state, "received"), (_, _) => ValueTask.CompletedTask,
            (_, _) => Task.FromResult(false), _ => { }, session.Token);
        SetPrivateField(viewer, "outbound", outbound);
        SetPrivateField(viewer, "session", session);
        SetPrivateField(viewer, "fileSession", exchange);
        try
        {
            var window = new RemoteWindow(17, "Synthetic folder", "Finder", "com.apple.finder", 640, 360);
            var source = new SourceChoice(SourceKind.Window, window.Id);
            var catalog = Catalog(source, [window]) with { Files = 2, FilesDrag = 1 };
            await exchange.UpdateCatalogAsync(catalog);
            await exchange.UpdatePairingAsync(true);
            ApplyCatalog(viewer, catalog);
            SetSyntheticPicture(viewer);
            InvokePrivate(viewer, "UpdateFileControls");
            var button = GetPrivateField<Button>(viewer, "filesButton");
            var get = GetPrivateField<Button>(viewer, "getFilesButton");
            if (button.Visibility != Visibility.Visible || !button.IsEnabled || get.Visibility != Visibility.Visible)
                throw new InvalidOperationException("Connected file actions are not available.");
            if (!viewer.CanAcceptFileDrop(view) || viewer.CanAcceptFileDrop(text.GetView()) || viewer.CanAcceptFileDrop(new DataPackage().GetView()))
                throw new InvalidOperationException("File drag eligibility accepted text or rejected storage items.");
            SetPrivateField(viewer, "fileOperation", true);
            if (viewer.CanAcceptFileDrop(view)) throw new InvalidOperationException("A busy file exchange accepted another drop.");
            SetPrivateField(viewer, "fileOperation", false);
            if (SourceChoice.Parse(catalog.Active) != source) throw new InvalidOperationException("File drop source changed.");
            CheckFileGeometry();
            InvokePrivate(viewer, "ShowFileReceipt", "Saved 1 file in Sill.");
            var root = (Grid)viewer.Content;
            await RenderAsync(root, 820, 550, Path.Combine(output, "viewer-files.png"));
            var stage = GetPrivateField<RemoteViewport>(viewer, "stage");
            GetPrivateField<ToggleSwitch>(viewer, "controlHost").IsOn = true;
            var center = new Point(stage.ActualWidth / 2, stage.ActualHeight / 2);
            long seen = GetPrivateField<long>(viewer, "sentInputCount");
            foreach (var role in new string?[] { "text", "control", null })
            {
                SetPrivateField(viewer, "titlebarPointer", new RemotePointer(.5, .5, true, seen, window.Id, role));
                if (viewer.FinderDragTarget(center, false) is not null)
                    throw new InvalidOperationException("Automatic file drag intercepted a text, control, or unknown target.");
            }
            SetPrivateField(viewer, "titlebarPointer", new RemotePointer(.5, .5, true, seen, window.Id, "file"));
            if (viewer.FinderDragTarget(center, false) is not { WindowID: 17, X: > .49 and < .51, Y: > .49 and < .51 })
                throw new InvalidOperationException("A confirmed Finder file did not map to the source window.");
            if (viewer.AppWindow.IsVisible) throw new InvalidOperationException("The file harness exposed the viewer.");
            viewer.ToggleSeamlessMode();
            InvokePrivate(viewer, "UpdateFileControls");
            if (!IsSeamless(viewer) || button.Visibility != Visibility.Visible || !button.IsEnabled)
                throw new InvalidOperationException("Seamless mode lost the file actions.");
            await RenderAsync(root, 490, 350, Path.Combine(output, "viewer-files-seamless.png"));
            if (GetPrivateField<StackPanel>(viewer, "fileActions").Visibility == Visibility.Visible)
                throw new InvalidOperationException("A completed send still requires a click to clear its receipt.");
            var receiptTimer = GetPrivateField<DispatcherTimer>(viewer, "fileReceiptTimer");
            receiptTimer.Interval = TimeSpan.FromMilliseconds(30);
            InvokePrivate(viewer, "ShowFileReceipt", "Saved 1 file in Sill.");
            await UntilAsync(() => GetPrivateField<Border>(viewer, "fileCard").Visibility == Visibility.Collapsed, "file receipt timeout");
            await exchange.UpdatePairingAsync(false);
            InvokePrivate(viewer, "UpdateFileControls");
            if (button.Visibility != Visibility.Collapsed || viewer.CanAcceptFileDrop(view))
                throw new InvalidOperationException("File actions remained after unpairing.");
            Console.WriteLine("PASS hidden viewer file actions, WinRT storage data, source and fit geometry.");
        }
        finally
        {
            SetPrivateField(viewer, "fileSession", null);
            SetPrivateField(viewer, "session", null);
            SetPrivateField(viewer, "outbound", null);
            await exchange.DisposeAsync();
            viewer.Close();
        }
    }

    private static void CheckFileGeometry()
    {
        var center = ViewerGeometry.MapPointer(new Point(400, 300), 800, 600, 640, 360, ViewerPictureSize.Fit, 1, false);
        var letterbox = ViewerGeometry.MapPointer(new Point(400, 20), 800, 600, 640, 360, ViewerPictureSize.Fit, 1, false);
        var topLeft = ViewerGeometry.MapPointer(new Point(0, 75), 800, 600, 640, 360, ViewerPictureSize.Fit, 1, false);
        var fill = ViewerGeometry.MapPointer(new Point(400, 300), 800, 600, 640, 360, ViewerPictureSize.Fill, 1, false);
        if (center is not { } c || Math.Abs(c.X - .5) > .001 || Math.Abs(c.Y - .5) > .001 || letterbox is not null ||
            topLeft is not { } p || Math.Abs(p.X) > .001 || Math.Abs(p.Y) > .001 ||
            fill is not { } f || Math.Abs(f.X - .5) > .001 || Math.Abs(f.Y - .5) > .001)
            throw new InvalidOperationException("File drop coordinates do not match the displayed picture.");
    }
}
