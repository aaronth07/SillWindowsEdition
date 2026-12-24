using System.Threading.Channels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Viewer;
using Windows.Foundation;

namespace Sill.Windows.UiTests;

public sealed partial class TestApplication
{
    private static async Task CheckCursorPolicyAsync(string output, string state, string encoder)
    {
        Directory.CreateDirectory(output);
        string directory = Path.Combine(state, "cursor-policy");
        Directory.CreateDirectory(directory);
        using var identity = HostIdentity.CreateEphemeral();
        var viewer = new ViewerWindow(new ViewerClient(identity, Path.Combine(directory, "hosts.dpapi"), encoder), false, directory);
        using var session = new CancellationTokenSource();
        SetPrivateField(viewer, "outbound", Channel.CreateUnbounded<WireMessage>());
        SetPrivateField(viewer, "session", session);
        try
        {
            var root = (Grid)viewer.Content;
            var source = new RemoteWindow(17, "Cursor test", "Editor", "org.example.editor", 640, 360);
            var catalog = Catalog(new(SourceKind.Window, source.Id), [source]);
            ApplyCatalog(viewer, catalog);
            SetSyntheticPicture(viewer);
            await RenderAsync(root, 820, 550, Path.Combine(output, "cursor-policy.png"));
            var stage = GetPrivateField<RemoteViewport>(viewer, "stage");
            var cursor = GetPrivateField<Canvas>(viewer, "cursorLayer");
            var image = GetPrivateField<Image>(viewer, "cursorImage");
            InvokePrivate(viewer, "AcceptRemotePointer", new RemotePointer(.25, .5, true, 0));
            viewer.CreateCallbacks().Cursor!(new RemoteCursor(5, 12, 12, 23, Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAwAAAAXCAYAAAA/ZK6/AAAAX0lEQVR4nO2U2wrAIAxDTf//nzMcumVpH7p3Dwi9JCpCHUMgSc2remjdmysmgEcEFe3GTDWeYBVeqxldWF0pNT1Phg5xDA2iI1KOocPnlXxEq5H9PXG+4Y2dsFem82tc+k9MAP3GK6kAAAAASUVORK5CYII=")));
            InvokePrivate(viewer, "PumpRemoteCursor");
            await UntilAsync(() => image.Source is BitmapImage { PixelWidth: 12 }, "app host cursor shape decoding");
            AssertCursor(false, false, "host shape outside the picture");

            Point Center() => new(stage.ActualWidth / 2, stage.ActualHeight / 2);
            Point RootPoint(Point point) => stage.TransformToVisual(root).TransformPoint(point);
            if (viewer.PicturePointAt(RootPoint(Center())) is null)
                throw new InvalidOperationException("The rendered app center did not participate in stream hover hit testing.");
            var bounds = ViewerCornerMaskGeometry.ForPicture(stage.ActualWidth, stage.ActualHeight, 640, 360,
                ViewerPictureSize.Fit, stage.XamlRoot.RasterizationScale, false)!.Value;
            Point letterbox = bounds.Left > .1 ? new(0, stage.ActualHeight / 2) : new(stage.ActualWidth / 2, 0);
            if (viewer.PicturePointAt(RootPoint(letterbox)) is not null ||
                viewer.PicturePointAt(RootPoint(new(bounds.Left + 1, bounds.Top + 1))) is not null)
                throw new InvalidOperationException("A letterbox bar or cropped source corner counted as direct stream hover.");
            var caption = GetPrivateField<TitleBar>(viewer, "nativeCaption");
            Point captionPoint = caption.TransformToVisual(root).TransformPoint(new(caption.ActualWidth / 2, caption.ActualHeight / 2));
            if (viewer.PicturePointAt(captionPoint) is not null)
                throw new InvalidOperationException("The native caption counted as direct stream hover.");

            SetPrivateField(viewer, "lastPointer", Center());
            InvokePrivate(viewer, "UpdateRemoteCursorPositionCore", true);
            AssertCursor(true, true, "host shape directly over app pixels");
            if (Math.Abs(Canvas.GetLeft(image) + 5 - Center().X) > .01 || Math.Abs(Canvas.GetTop(image) + 12 - Center().Y) > .01)
                throw new InvalidOperationException("The local pointer did not own the host cursor hotspot.");
            await RenderAsync(root, 820, 550, Path.Combine(output, "app-cursor.png"));
            InvokePrivate(viewer, "UpdateRemoteCursorPositionCore", false);
            if (stage.UsesTransparentCursor) throw new InvalidOperationException("The native pointer remained hidden during cursor exit.");
            InvokePrivate(viewer, "UpdateRemoteCursorPositionCore", true);
            await Task.Delay(160);
            AssertCursor(true, true, "stationary return cancels the previous fade");
            if (cursor.Opacity != 1) throw new InvalidOperationException("The returning cursor was still fading.");
            InvokePrivate(viewer, "UpdateRemoteCursorPositionCore", false);
            await UntilAsync(() => cursor.Visibility == Visibility.Collapsed, "stationary exit hides the app pointer");
            var control = GetPrivateField<ToggleSwitch>(viewer, "controlHost");
            control.IsOn = false;
            InvokePrivate(viewer, "UpdateRemoteCursorPositionCore", true);
            AssertCursor(false, true, "view-only app hover keeps the host cursor");
            if (Canvas.GetLeft(image) + 5 >= Center().X)
                throw new InvalidOperationException("Local hover replaced the monitored host position.");
            InvokePrivate(viewer, "UpdateRemoteCursorPositionCore", false);
            AssertCursor(false, true, "view-only monitoring continues outside the picture");
            InvokePrivate(viewer, "AcceptRemotePointer", new RemotePointer(Inside: false, Seen: 0));
            AssertCursor(false, false, "view-only host exit");
            control.IsOn = true;

            var overlay = new Border { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
            Grid.SetRowSpan(overlay, root.RowDefinitions.Count);
            root.Children.Add(overlay);
            root.UpdateLayout();
            if (viewer.PicturePointAt(RootPoint(Center())) is not null)
                throw new InvalidOperationException("Local overlay chrome did not exclude direct stream hover.");
            root.Children.Remove(overlay);
            InvokePrivate(viewer, "UpdateRemoteCursorPositionCore", true);
            InvokePrivate(viewer, "UpdateRemoteCursorPosition");
            await UntilAsync(() => cursor.Visibility == Visibility.Collapsed, "focus leaves the hidden viewer");
            AssertCursor(false, false, "host cursor after focus leaves the hidden viewer");

            InvokePrivate(viewer, "AcceptRemotePointer", new RemotePointer(Inside: false, Seen: 0));
            AssertCursor(false, false, "explicit host outside report");
            InvokePrivate(viewer, "UpdateRemoteCursorPositionCore", true);
            AssertCursor(true, true, "stationary app return after a host outside report");
            ApplyCatalog(viewer, Catalog(new(SourceKind.Desktop), []));
            AssertCursor(false, false, "source reset");
            SetSyntheticPicture(viewer);
            SetPrivateField(viewer, "lastPointer", Center());
            InvokePrivate(viewer, "UpdateRemoteCursorPositionCore", true);
            AssertCursor(true, true, "host cursor directly over desktop pixels");
            InvokePrivate(viewer, "UpdateRemoteCursorPositionCore", false);
            await UntilAsync(() => cursor.Visibility == Visibility.Collapsed, "desktop cursor fade");
            AssertCursor(false, false, "Windows cursor restored outside the desktop picture");
            SetPrivateField(viewer, "sentInputCount", 5L);
            InvokePrivate(viewer, "AcceptRemotePointer", new RemotePointer(Inside: false, Seen: 4));
            InvokePrivate(viewer, "UpdateRemoteCursorPositionCore", true);
            AssertCursor(true, true, "stale outside report preserves newer local input");
            InvokePrivate(viewer, "AcceptRemotePointer", new RemotePointer(Inside: false, Seen: 5));
            InvokePrivate(viewer, "UpdateRemoteCursorPositionCore", true);
            AssertCursor(true, true, "stationary desktop return despite an acknowledged outside report");
            ApplyCatalog(viewer, catalog);
            SetSyntheticPicture(viewer);
            GetPrivateField<RadioButtons>(viewer, "seamlessHeaderStyle").SelectedIndex = 0;
            viewer.ToggleSeamlessMode();
            await RenderAsync(root, 820, 550, Path.Combine(output, "frameless-input.png"));
            CheckTitlebarSelection(viewer, stage, source.Id);
            ApplyCatalog(viewer, Catalog(new(SourceKind.Window, source.Id), [source], locked: true));
            AssertCursor(false, false, "host privacy lock");
            InvokePrivate(viewer, "ClearView");
            AssertCursor(false, false, "disconnect");
            if (viewer.AppWindow.IsVisible) throw new InvalidOperationException("Cursor policy checks exposed the hidden viewer.");
            Console.WriteLine("PASS host cursor shape decoding for app sources, direct picture hover, letterbox/corner/chrome exclusion, stationary exit, focus exit, desktop restoration, privacy and disconnect.");

            void AssertCursor(bool transparent, bool visible, string context)
            {
                if (stage.UsesTransparentCursor != transparent || (cursor.Visibility == Visibility.Visible) != visible)
                    throw new InvalidOperationException($"Cursor state failed for {context}.");
            }
        }
        finally { viewer.Close(); }
    }

    private static void CheckTitlebarSelection(ViewerWindow viewer, RemoteViewport stage, uint window)
    {
        var point = ViewerCursorGeometry.ToStage(new(.5, .055), stage.ActualWidth, stage.ActualHeight, 640, 360,
            ViewerPictureSize.Fill, stage.XamlRoot.RasterizationScale, true) ?? throw new InvalidOperationException("Missing title bar test point.");
        var reader = GetPrivateField<Channel<WireMessage>>(viewer, "outbound").Reader;
        string[] Input()
        {
            var actions = new List<string>();
            while (reader.TryRead(out var packet))
                if (packet.Kind == MessageKind.Input)
                {
                    using var data = System.Text.Json.JsonDocument.Parse(packet.Payload);
                    actions.Add(data.RootElement.GetProperty("pointer").GetProperty("_0").GetString()!);
                }
            return actions.ToArray();
        }
        void Hit(string? role) => InvokePrivate(viewer, "AcceptRemotePointer", new RemotePointer(.5, .055, true,
            GetPrivateField<long>(viewer, "sentInputCount"), window, role));
        Input();
        foreach (string? role in new[] { "text", "control", null })
        {
            Hit(role);
            SetPrivateField(viewer, "lastPointer", point);
            InvokePrivate(viewer, "UpdateRemoteCursorPositionCore", true);
            if (stage.UsesTextCursor != (role == "text")) throw new InvalidOperationException("Incorrect cursor at a Mac title bar control.");
            if (!viewer.PressStreamPointer("left", point, 1, true, 0, () => true) || !Input().SequenceEqual(["leftDown"]))
                throw new InvalidOperationException("The remote title bar control lost the original press.");
            Hit("background"); // A delayed host reply during a selection must not redirect the drag.
            InvokePrivate(viewer, "UpdateRemoteCursorPositionCore", true);
            if (stage.UsesTextCursor != (role == "text"))
                throw new InvalidOperationException("A host pointer update changed the cursor during a text drag.");
            var end = new Point(point.X + 38, point.Y);
            if (viewer.MoveStreamPointer(1, end, true) != StreamDrag.Remote ||
                !viewer.ReleaseStreamPointer("left", end, 1) || !Input().SequenceEqual(["move", "leftUp"]))
                throw new InvalidOperationException("An in-progress text or menu selection lost its drag or release.");
        }
        Hit("background");
        if (!viewer.PressStreamPointer("left", point, 1, true, 0, () => true) || Input().Length != 0 ||
            !viewer.ReleaseStreamPointer("left", point, 1) || !Input().SequenceEqual(["leftDown", "leftUp"]))
            throw new InvalidOperationException("A confirmed Mac title click was not preserved.");
        var dragged = new Point(point.X + 30, point.Y);
        Hit("background");
        viewer.PressStreamPointer("left", point, 1, true, 0, () => true);
        if (viewer.MoveStreamPointer(1, dragged, true) != StreamDrag.MoveWindow || Input().Length != 0)
            throw new InvalidOperationException("The positively identified window title did not initiate a local drag.");
        Hit("background");
        viewer.PressStreamPointer("left", point, 1, true, 0, () => true);
        SetPrivateField(viewer, "titlebarPointer", null);
        if (viewer.MoveStreamPointer(1, dragged, true) != StreamDrag.MoveWindow || Input().Length != 0)
            throw new InvalidOperationException("Missing metadata redirected a held drag to the host.");
        Hit("background");
        viewer.PressStreamPointer("left", point, 1, true, 0, () => true);
        Hit("text");
        if (viewer.MoveStreamPointer(1, dragged, true) != StreamDrag.Remote ||
            !viewer.ReleaseStreamPointer("left", point, 1) || !Input().SequenceEqual(["leftDown", "move", "move", "leftUp"]))
            throw new InvalidOperationException("A changed Mac control or a coalesced final move lost the selection endpoint.");
        StockTitlebar();
        Console.WriteLine("PASS frameless Mac title drags, empty search field, text, dropdowns, delayed reports and clicks.");

        void StockTitlebar()
        {
            const int width = 1280, height = 720;
            var pixels = System.Buffers.ArrayPool<byte>.Shared.Rent(width * height * 4);
            using var frame = new ViewerVideoFrame(pixels, bgra: new(width, height, TopDown: true));
            pixels.AsSpan().Fill(42);
            SetPrivateField(viewer, "titlebarPointer", null);
            InvokePrivate(viewer, "ObserveTitlebar", frame, width, height);
            if (!viewer.PressStreamPointer("left", point, 1, true, 0, () => true) || Input().Length != 0 ||
                viewer.MoveStreamPointer(1, dragged, true) != StreamDrag.MoveWindow || Input().Length != 0)
                throw new InvalidOperationException("Dragging blank stock Mac title space sent a remote press.");
            viewer.PressStreamPointer("left", point, 1, true, 0, () => true);
            if (viewer.MoveStreamPointer(1, new(point.X + 1, point.Y), true) != StreamDrag.Pending ||
                !viewer.ReleaseStreamPointer("left", point, 1) || !Input().SequenceEqual(["leftDown", "leftUp"]))
                throw new InvalidOperationException("A click or small hand movement in the title bar must remain a Mac click.");
            var band = GetPrivateField<ViewerWindow.TitlebarBand>(viewer, "titlebarBand");
            if (band.ClearAt(new(.05, .055)) || band.ClearAt(new(.5, .3)))
                throw new InvalidOperationException("A traffic light or app content could move the Windows viewer.");
            for (int y = 12; y < 70; y++) pixels.AsSpan((y * width + 430) * 4, 420 * 4).Fill(57);
            band.Update(frame, width, height);
            if (!viewer.PressStreamPointer("left", point, 1, true, 0, () => true) ||
                viewer.MoveStreamPointer(1, dragged, true) != StreamDrag.Remote ||
                !viewer.ReleaseStreamPointer("left", dragged, 1) || !Input().SequenceEqual(["leftDown", "move", "leftUp"]))
                throw new InvalidOperationException("A blank search field must still accept a remote selection.");
            if (!band.ClearAt(new(.75, .055))) throw new InvalidOperationException("A field blocked the whole title bar.");
        }
    }
}
