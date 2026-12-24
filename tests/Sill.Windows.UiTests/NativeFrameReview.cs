using System.Buffers;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Microsoft.UI.Xaml.Controls;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Video;
using Sill.Windows.Viewer;

namespace Sill.Windows.UiTests;

public sealed partial class TestApplication
{
    // This fixture uses a cloaked viewer owned by this process and generated content.
    private static async Task CheckNativeFrameAsync(string state)
    {
        using var identity = HostIdentity.CreateEphemeral();
        var viewer = new ViewerWindow(new ViewerClient(identity, Path.Combine(state, "hosts.dpapi"), ""), false, state);
        try
        {
            var root = (Grid)viewer.Content;
            await RenderAsync(root, 820, 550, Path.Combine(state, "frame.png"));
            root.Width = root.Height = double.NaN;
            nint handle = WinRT.Interop.WindowNative.GetWindowHandle(viewer);
            if (viewer.AppWindow.IsVisible) throw new InvalidOperationException("Frame fixture exposed the viewer.");
            Console.WriteLine($"Native frame fixture DPI: {GetFrameDpi(handle)}.");
            int cloak = 1;
            int cloakResult = ViewerChromeNative.DwmSetWindowAttribute(handle, 13, ref cloak, sizeof(int));
            if (cloakResult < 0) throw new InvalidOperationException($"Could not cloak fixture: 0x{cloakResult:X8}.");
            int beforeShow = DwmGetWindowAttribute(handle, 14, out int beforeShowState, sizeof(int));
            if (beforeShow < 0 || beforeShowState == 0)
                throw new InvalidOperationException("Fixture cloak could not be verified before showing the window.");
            ShowFrameWindow(handle, 4); // SW_SHOWNOACTIVATE
            await Task.Delay(200);
            int cloakRead = DwmGetWindowAttribute(handle, 14, out int cloakState, sizeof(int));
            if (cloakRead < 0 || cloakState == 0) throw new InvalidOperationException("Fixture was not cloaked.");
            CheckFrameState(viewer, false);
            SetPrivateField(viewer, "isSeamless", true);
            InvokePrivate(viewer, "UpdateViewerTitleBar");
            CheckFrameState(viewer, true);
            CheckSeamlessClientInput(viewer);
            var input = Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(viewer.AppWindow.Id);
            var topBorders = input.GetRegionRects(Microsoft.UI.Input.NonClientRegionKind.TopBorder);
            int inset = ViewerChromeNative.ResizeBorder(handle);
            var client = viewer.AppWindow.ClientSize;
            if (!topBorders.Any(rect => rect.X == inset && rect.Y == 0 &&
                rect.Width == client.Width - inset * 2 && rect.Height == inset))
                throw new InvalidOperationException("The top resize region did not follow the client size and DPI.");
            CheckFrameHitTests(handle);
            await CheckHostResizeDeliveryAsync(viewer);
            SetPrivateField(viewer, "isSeamless", false);
            InvokePrivate(viewer, "UpdateViewerTitleBar");
            CheckFrameState(viewer, false);
            if (input.GetRegionRects(Microsoft.UI.Input.NonClientRegionKind.TopBorder) is { Length: > 0 })
                throw new InvalidOperationException("The immersive top resize region was not cleared on restore.");
            Console.WriteLine("PASS cloaked native viewer frame restoration and resize hit tests.");
        }
        finally { viewer.Close(); }
    }

    private static async Task CheckHostResizeDeliveryAsync(ViewerWindow viewer)
    {
        using var session = new CancellationTokenSource();
        var commands = Channel.CreateUnbounded<WireMessage>();
        SetPrivateField(viewer, "session", session);
        SetPrivateField(viewer, "outbound", commands);
        try
        {
            var target = new SourceChoice(SourceKind.Window, 17);
            var catalog = Catalog(target, [new(17, "Layout fixture", "Editor")]);
            ApplyCatalog(viewer, catalog);
            InvokePrivate(viewer, "UpdateHostSettings", new RemoteHostSettings(new(60, 8_000_000, 1, true, true), false, true, true));
            var panel = GetPrivateField<ScrollViewer>(viewer, "pictureScroll");
            viewer.Content.UpdateLayout();
            await UntilAsync(() => panel.ActualWidth > 0 && panel.ActualHeight > 0, "measured picture");
            await UntilAsync(() => commands.Reader.TryPeek(out _), "first measured viewport");
            var initial = ReadViewports();
            if (initial.Count == 0 || initial[^1].Width != panel.ActualWidth || initial[^1].Height != panel.ActualHeight)
                throw new InvalidOperationException("The first viewport must use the measured picture.");
            var root = (Grid)viewer.Content;
            var caption = GetPrivateField<Border>(viewer, "seamlessTitleStrip");
            double captionHeight = caption.Visibility == Microsoft.UI.Xaml.Visibility.Visible ? caption.ActualHeight : 0;
            if (initial[^1].Screen is not { } screen || screen.Scale != root.XamlRoot.RasterizationScale ||
                initial[^1].Room != new ViewerViewportRoom(root.ActualWidth, root.ActualHeight - captionHeight))
                throw new InvalidOperationException("The viewport mixed logical room dimensions with physical display pixels or the current DPI scale.");

            // AppWindow.Resize has no modal gesture. It follows the same path as keyboard or snap resizes.
            var start = viewer.AppWindow.Size;
            foreach (int change in new[] { 30, 60, 90 })
            {
                viewer.AppWindow.Resize(new(start.Width + change, start.Height + change / 2));
                await Task.Delay(40);
                viewer.Content.UpdateLayout();
                InvokePrivate(viewer, "SendPendingViewport");
            }
            if (ReadViewports().Count != 0)
                throw new InvalidOperationException("A virtual host received intermediate sizes during the resize sequence.");
            await UntilAsync(() => commands.Reader.TryPeek(out _), "final native resize");
            var delivered = ReadViewports();
            if (delivered.Count != 1 || delivered[0].Width == initial[^1].Width ||
                delivered[0].Width != panel.ActualWidth || delivered[0].Height != panel.ActualHeight)
                throw new InvalidOperationException("The virtual host did not receive exactly the final measured size.");

            InvokePrivate(viewer, "UpdateHostSettings", new RemoteHostSettings(new(60, 8_000_000, 1, true, false), false, true, true));
            viewer.AppWindow.Resize(start);
            await Task.Delay(80);
            viewer.Content.UpdateLayout();
            InvokePrivate(viewer, "SendPendingViewport");
            if (ReadViewports().Count == 0)
                throw new InvalidOperationException("A physical host lost live window resizing.");

            // A running stream reports the capture target actually in use, including a
            // physical fallback when the host still prefers a virtual display.
            InvokePrivate(viewer, "UpdateHostSettings", new RemoteHostSettings(new(60, 8_000_000, 1, true, true), false, true, true,
                new(640, 360, 60, 8, false)));
            viewer.AppWindow.Resize(new(start.Width + 120, start.Height + 60));
            await Task.Delay(80);
            viewer.Content.UpdateLayout();
            InvokePrivate(viewer, "SendPendingViewport");
            if (ReadViewports().Count == 0)
                throw new InvalidOperationException("An explicitly physical running stream inherited virtual-display resize delays from the host preference.");

            InvokePrivate(viewer, "OnEnteredMoveSize", null, null);
            viewer.AppWindow.Resize(new(start.Width + 150, start.Height + 75));
            await Task.Delay(80);
            viewer.Content.UpdateLayout();
            InvokePrivate(viewer, "SendPendingViewport");
            if (ReadViewports().Count == 0)
                throw new InvalidOperationException("A physical running stream stopped updating during a native resize gesture.");

            var next = new SourceChoice(SourceKind.Window, 18);
            InvokePrivate(viewer, "RequestSource", next);
            ReadViewports();
            viewer.AppWindow.Resize(new(start.Width + 180, start.Height + 90));
            await Task.Delay(80);
            viewer.Content.UpdateLayout();
            InvokePrivate(viewer, "SendPendingViewport");
            if (ReadViewports().Count != 0)
                throw new InvalidOperationException("A pending source used stale physical-stream metadata to send an intermediate native resize.");
            InvokePrivate(viewer, "OnExitedMoveSize", null, null);
            await UntilAsync(() => commands.Reader.TryPeek(out _), "settled pending-source viewport");
            var pending = ReadViewports();
            if (pending.Count != 1 || pending[0].Width != panel.ActualWidth || pending[0].Height != panel.ActualHeight)
                throw new InvalidOperationException("The pending source did not receive its final settled viewport.");
            ApplyCatalog(viewer, Catalog(next, [new(18, "Second layout fixture", "Editor")]));
            InvokePrivate(viewer, "UpdateHostSettings", new RemoteHostSettings(new(60, 8_000_000, 1, true, true), false, true, true,
                new(640, 360, 60, 8, true)));
            await Task.Delay(300);
            ReadViewports();

            // Backpressure must retry the latest measured size and acknowledge only
            // the viewport accepted by the queue.
            var bounded = Channel.CreateBounded<WireMessage>(1);
            bounded.Writer.TryWrite(ViewerCommands.Keyframe());
            SetPrivateField(viewer, "outbound", bounded);
            var schedule = GetPrivateField<ViewerViewportSchedule>(viewer, "viewportSchedule");
            var acknowledged = schedule.LastSent;
            foreach (int change in new[] { 210, 240 })
            {
                viewer.AppWindow.Resize(new(start.Width + change, start.Height + change / 2));
                await Task.Delay(300);
                viewer.Content.UpdateLayout();
                InvokePrivate(viewer, "SendPendingViewport");
                if (schedule.LastSent != acknowledged || schedule.DueAt is null || session.IsCancellationRequested)
                    throw new InvalidOperationException("A full command queue lost the pending resize or acknowledged an undelivered viewport.");
            }
            bounded.Reader.TryRead(out _);
            await UntilAsync(() => bounded.Reader.TryPeek(out var message) && message.Kind == MessageKind.Viewport,
                "latest viewport retry after queue pressure");
            if (!bounded.Reader.TryRead(out var retried) || Wire.Decode<ViewerViewport>(retried.Payload) is not { } latest ||
                latest.Width != panel.ActualWidth || latest.Height != panel.ActualHeight || schedule.LastSent != latest)
                throw new InvalidOperationException("The resize retry did not use and acknowledge the final measured size.");
            SetPrivateField(viewer, "outbound", commands);

            var userPosition = viewer.AppWindow.Position;
            ApplyCatalog(viewer, Catalog(new(SourceKind.None), [new(18, "Second layout fixture", "Editor")]));
            if (!IsSeamless(viewer)) throw new InvalidOperationException("A temporary capture pause exited seamless mode.");
            viewer.AppWindow.Resize(new(start.Width + 270, start.Height + 135));
            await Task.Delay(1200);
            QueueFrame(128, 72);
            InvokePrivate(viewer, "PresentLatestFrame");
            if (!IsSeamless(viewer) || GetPrivateField<int>(viewer, "imageWidth") != 0 ||
                GetPrivateField<object?>(viewer, "latestFrame") is not null)
                throw new InvalidOperationException("A recoverable capture pause longer than one second lost seamless mode or displayed a queued frame.");
            viewer.Content.UpdateLayout();
            InvokePrivate(viewer, "SendPendingViewport");
            if (ReadViewports().Count != 0)
                throw new InvalidOperationException("The suspended source received a viewport before capture resumed.");
            var userSize = viewer.AppWindow.Size;
            ApplyCatalog(viewer, Catalog(next, [new(18, "Second layout fixture", "Editor")]));
            await UntilAsync(() => commands.Reader.TryPeek(out _), "resumed final viewport");
            var resumed = ReadViewports();
            if (resumed.Count != 1 || resumed[0].Width != panel.ActualWidth || resumed[0].Height != panel.ActualHeight ||
                viewer.AppWindow.Size != userSize || viewer.AppWindow.Position != userPosition)
                throw new InvalidOperationException("Resuming capture lost the final viewport or changed the user window bounds.");

            foreach (var dimensions in new[] { (Width: 320, Height: 180), (Width: 240, Height: 360), (Width: 640, Height: 360) })
            {
                QueueFrame(dimensions.Width, dimensions.Height);
                InvokePrivate(viewer, "PresentLatestFrame");
                await UntilAsync(() => !GetPrivateField<bool>(viewer, "presenting") &&
                    GetPrivateField<int>(viewer, "imageWidth") == dimensions.Width &&
                    GetPrivateField<int>(viewer, "imageHeight") == dimensions.Height, "resized generated frame presentation");
                if (viewer.AppWindow.Size != userSize || viewer.AppWindow.Position != userPosition)
                    throw new InvalidOperationException("A changing remote frame size changed the user window bounds.");
            }
            // Exercise the receiver's source change before publishing each catalog.
            // A static window can deliver its only frame before the next UI render.
            await using (var decoder = new ViewerVideoSession("", frame => frame.Dispose(),
                () => InvokePrivate(viewer, "ClearPendingVideo"), false, session.Token))
            {
                QueueFrame(128, 72);
                await decoder.ChangeSourceAsync(true);
                SetPrivateField(viewer, "latestCatalog", Catalog(target, [new(17, "Layout fixture", "Editor")]));
                InvokePrivate(viewer, "PresentLatestFrame");
                if (GetPrivateField<int>(viewer, "imageWidth") != 0 || GetPrivateField<object?>(viewer, "latestFrame") is not null)
                    throw new InvalidOperationException("A source transition displayed a queued frame from the previous window.");
                QueueFrame(128, 72);
                await decoder.ChangeSourceAsync(true);
                SetPrivateField(viewer, "latestCatalog", Catalog(next, [new(18, "Second layout fixture", "Editor")]));
                QueueFrame(256, 144);
                InvokePrivate(viewer, "PresentLatestFrame");
                await UntilAsync(() => !GetPrivateField<bool>(viewer, "presenting") &&
                    GetPrivateField<int>(viewer, "imageWidth") == 256 && GetPrivateField<int>(viewer, "imageHeight") == 144,
                    "first frame retained across a catalog change");

                // Publish the next window while UpdateCatalog is still drawing the current one.
                // Its only frame must stay queued until the matching catalog is applied.
                var status = GetPrivateField<TextBlock>(viewer, "status");
                status.Text = "";
                long changed = status.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
                {
                    InvokePrivate(viewer, "ClearPendingVideo");
                    SetPrivateField(viewer, "latestCatalog", Catalog(target, [new(17, "Layout fixture", "Editor")]));
                    QueueFrame(288, 162);
                });
                try
                {
                    SetPrivateField(viewer, "latestCatalog", Catalog(next, [new(18, "Second layout fixture", "Editor")]));
                    InvokePrivate(viewer, "PresentLatestFrame");
                }
                finally { status.UnregisterPropertyChangedCallback(TextBlock.TextProperty, changed); }
                if (GetPrivateField<object?>(viewer, "latestFrame") is null || GetPrivateField<int>(viewer, "imageWidth") != 0)
                    throw new InvalidOperationException("The next window's frame was lost or displayed with the old catalog.");
                InvokePrivate(viewer, "PresentLatestFrame");
                await UntilAsync(() => !GetPrivateField<bool>(viewer, "presenting") &&
                    GetPrivateField<int>(viewer, "imageWidth") == 288 && GetPrivateField<int>(viewer, "imageHeight") == 162,
                    "first frame retained when the catalog arrives during rendering");
            }
            CheckFrameHitTests(WinRT.Interop.WindowNative.GetWindowHandle(viewer));
            InvokePrivate(viewer, "ExitSeamlessMode");
            if (viewer.AppWindow.Size != userSize || viewer.AppWindow.Position != userPosition)
                throw new InvalidOperationException("Exiting seamless mode changed the user window bounds above the regular minimum size.");
            Console.WriteLine("PASS cloaked AppWindow resizing sends one final virtual size and live physical sizes on an isolated connection.");
            Console.WriteLine("PASS native gesture source changes, queue retries, capture suspension and user window bounds on seamless restore.");
            Console.WriteLine("PASS viewport room and DPI units, changing generated frame sizes and queued-frame clearing during source transitions.");

            // A fixed-size Mac app cannot adapt to the viewer. Fit it once and leave the user's
            // later sizing alone, including when the encoder changes the frame dimensions.
            InvokePrivate(viewer, "UpdateHostSettings", new RemoteHostSettings(new(60, 8_000_000, 1, true, false), false, false, true));
            viewer.ToggleSeamlessMode();
            await CheckAspectAsync(16, 9);
            var landscape = viewer.AppWindow.Size;
            var header = GetPrivateField<RadioButtons>(viewer, "seamlessHeaderStyle");
            header.SelectedIndex = 1;
            await CheckAspectAsync(16, 9);
            var strip = viewer.AppWindow.Size;
            header.SelectedIndex = 3;
            await CheckAspectAsync(16, 9);
            RequireResize(viewer.AppWindow.Size == strip, "Changing the title material resized the picture.");
            header.SelectedIndex = 0;
            await CheckAspectAsync(16, 9);
            RequireResize(viewer.AppWindow.Size == landscape, "Hiding the title strip changed the original app bounds.");
            var workArea = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(viewer.AppWindow.Id,
                Microsoft.UI.Windowing.DisplayAreaFallback.Nearest).WorkArea;
            viewer.AppWindow.Move(new(userPosition.X, workArea.Y + workArea.Height - landscape.Height));
            header.SelectedIndex = 1;
            await CheckAspectAsync(16, 9);
            RequireResize(viewer.AppWindow.Size.Height <= landscape.Height, "Title strip extended below the work area.");
            header.SelectedIndex = 0;
            await CheckAspectAsync(16, 9);
            RequireResize(viewer.AppWindow.Size == landscape, "Toggling at the bottom of the work area shrank the picture.");
            viewer.AppWindow.Move(userPosition);
            ApplyCatalog(viewer, Catalog(next, [new(18, "Second layout fixture", "Editor")]));
            QueueFrame(240, 320);
            InvokePrivate(viewer, "PresentLatestFrame");
            await CheckAspectAsync(3, 4);
            ApplyCatalog(viewer, catalog);
            QueueFrame(288, 162);
            InvokePrivate(viewer, "PresentLatestFrame");
            await CheckAspectAsync(16, 9);
            RequireResize(viewer.AppWindow.Size == landscape, "Switching back shrank a previously fitted window.");
            viewer.ToggleSeamlessMode();
            RequireResize(viewer.AppWindow.Size == userSize && viewer.AppWindow.Position == userPosition,
                "The original viewer size was lost after automatic fitting.");
            viewer.ToggleSeamlessMode();
            viewer.AppWindow.Resize(new(userSize.Width + 42, userSize.Height + 16));
            await Task.Delay(100);
            var manual = viewer.AppWindow.Size;
            QueueFrame(320, 240);
            InvokePrivate(viewer, "PresentLatestFrame");
            await UntilAsync(() => GetPrivateField<int>(viewer, "imageWidth") == 320, "change of encoding size");
            viewer.ToggleSeamlessMode();
            RequireResize(viewer.AppWindow.Size == manual, "The viewer overrode a manual resize.");
            Console.WriteLine("PASS fixed-window aspect ratio, title strip, portrait switch, automatic restore and manual resize.");

            async Task CheckAspectAsync(int w, int h)
            {
                await Task.Delay(125);
                viewer.Content.UpdateLayout();
                RequireResize(IsSeamless(viewer) && panel.ActualHeight > 0 && Math.Abs(panel.ActualWidth * h / w - panel.ActualHeight) < 1.5,
                    $"Expected a {w}:{h} picture. Received {panel.ActualWidth}x{panel.ActualHeight}.");
            }
        }
        finally
        {
            SetPrivateField(viewer, "session", null);
            SetPrivateField(viewer, "outbound", null);
        }
        List<ViewerViewport> ReadViewports()
        {
            var result = new List<ViewerViewport>();
            while (commands.Reader.TryRead(out var message))
                if (message.Kind == MessageKind.Viewport && Wire.Decode<ViewerViewport>(message.Payload) is { } value) result.Add(value);
            return result;
        }
        void QueueFrame(int width, int height)
        {
            var pixels = ArrayPool<byte>.Shared.Rent(checked(width * height * 4));
            Array.Clear(pixels, 0, width * height * 4);
            InvokePrivate(viewer, "ReceiveVideoFrame", new ViewerVideoFrame(pixels, bgra: new(width, height)));
        }
    }

    private static void CheckFrameState(ViewerWindow viewer, bool immersive)
    {
        nint handle = WinRT.Interop.WindowNative.GetWindowHandle(viewer);
        const int corner = 2; // DWMWCP_ROUND
        CheckNativeDwmBorderAttribute(viewer, immersive);
        int read = DwmGetWindowAttribute(handle, 33, out int actual, sizeof(int));
        if (read < 0) Console.WriteLine($"SKIP DWM corner readback: 0x{read:X8}.");
        else if (actual != corner) throw new InvalidOperationException($"DWM corner preference readback was {actual}, expected {corner}.");
        else Console.WriteLine($"PASS DWM rounded corner preference in {(immersive ? "immersive" : "normal")} mode.");
        int write = WindowChrome.ApplyBorder(handle, immersive);
        if (write < 0) throw new InvalidOperationException($"DWM border write failed: 0x{write:X8}.");
        if (!immersive && !AppAppearance.HighContrast)
        {
            // DWM exposes the visible frame width in physical pixels. Its resize hit region is wider.
            int widthResult = DwmGetWindowAttribute(handle, 37, out int physicalPixels, sizeof(int));
            if (widthResult < 0) Console.WriteLine("SKIP native visible frame width readback on this window.");
            else if (GetFrameDpi(handle) == 96 && physicalPixels != 1)
                throw new InvalidOperationException($"Expected a one-pixel native frame at 96 DPI, got {physicalPixels}.");
            else Console.WriteLine($"Native visible frame width: {physicalPixels} physical pixels.");
        }
        int requestedCorner = corner;
        write = ViewerChromeNative.DwmSetWindowAttribute(handle, 33, ref requestedCorner, sizeof(int));
        if (write < 0) throw new InvalidOperationException($"DWM corner preference write failed: 0x{write:X8}.");
    }

    private static void CheckFrameHitTests(nint handle)
    {
        if (!GetFrameRect(handle, out var rect)) throw new InvalidOperationException("Could not read fixture window bounds.");
        int midX = rect.Left + (rect.Right - rect.Left) / 2;
        int midY = rect.Top + (rect.Bottom - rect.Top) / 2;
        // HTLEFT, HTRIGHT, HTTOP and HTBOTTOM, respectively.
        (int x, int y, int expected)[] edges = [(rect.Left + 1, midY, 10), (rect.Right - 2, midY, 11),
            (midX, rect.Top + 1, 12), (midX, rect.Bottom - 2, 15),
            (rect.Left + 1, rect.Top + 1, 13), (rect.Right - 2, rect.Top + 1, 14),
            (rect.Left + 1, rect.Bottom - 2, 16), (rect.Right - 2, rect.Bottom - 2, 17)];
        Console.WriteLine($"Window bounds {rect.Left},{rect.Top},{rect.Right},{rect.Bottom}; resize inset {ViewerChromeNative.ResizeBorder(handle)}.");
        foreach (var (x, y, expected) in edges)
        {
            nint point = unchecked((nint)((y << 16) | (x & 0xffff)));
            int actual = (int)SendFrameMessage(handle, 0x84, 0, point);
            if (actual != expected) throw new InvalidOperationException($"Native resize hit test returned {actual}, expected {expected}.");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FrameRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", EntryPoint = "ShowWindow", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowFrameWindow(nint handle, int command);
    [DllImport("user32.dll", EntryPoint = "GetWindowRect", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFrameRect(nint handle, out FrameRect rect);
    [DllImport("user32.dll", EntryPoint = "GetDpiForWindow", ExactSpelling = true)]
    private static extern uint GetFrameDpi(nint handle);
    [DllImport("user32.dll", EntryPoint = "SendMessageW", ExactSpelling = true)]
    private static extern nint SendFrameMessage(nint handle, uint message, nuint wParam, nint lParam);
}
