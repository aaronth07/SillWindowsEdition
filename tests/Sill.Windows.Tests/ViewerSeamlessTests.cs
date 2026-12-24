using System.Text.Json;
using Sill.Windows.Protocol;
using Sill.Windows.Viewer;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class ViewerSeamlessTests
{
    internal static void Run()
    {
        Check(ViewerModePolicy.CanEnterSeamless(true, false, SourceKind.Window), "a live app window offers seamless mode");
        Check(!ViewerModePolicy.CanEnterSeamless(false, false, SourceKind.Window), "a disconnected viewer cannot enter seamless mode");
        Check(!ViewerModePolicy.CanEnterSeamless(true, true, SourceKind.Window), "privacy pause prevents seamless mode");
        Check(!ViewerModePolicy.CanEnterSeamless(true, false, SourceKind.Desktop) &&
            !ViewerModePolicy.CanEnterSeamless(true, false, SourceKind.None), "seamless mode requires an individual app window");
        foreach (int preference in new[] { -1, 0, 1, 2, 99 })
            Check(ViewerModePolicy.PictureSize(true, preference) == ViewerPictureSize.Fill, "seamless fills the canvas independently of saved picture size");
        Check(ViewerModePolicy.PictureSize(false, 2) == ViewerPictureSize.ActualPixels &&
            ViewerModePolicy.PictureSize(false, 99) == ViewerPictureSize.Fit, "returning to the viewer restores a supported picture size");
        Check(ViewerModePolicy.TextScale(true, null) == 1 && ViewerModePolicy.TextScale(true, 1.5) == 1.5,
            "seamless defaults to host resizing at 100% and honors an explicit text size");
        Check(ViewerModePolicy.TextScale(false, null) == null && ViewerModePolicy.TextScale(false, 1.5) == 1.5,
            "normal viewer keeps its independent text-size preference");

        var room = ViewerModePolicy.Room(1200, 900, 40);
        Check(room == new ViewerViewportRoom(1200, 860), "viewport room excludes only the integrated local caption");
        Check(ViewerModePolicy.Room(1200, 900, 40) == room, "opening local controls keeps the available window room stable");
        Check(ViewerModePolicy.Room(1400, 1000, 40) != room, "a native window resize changes the host room");
        Check(ViewerModePolicy.Room(0, double.NaN, double.NaN) == new ViewerViewportRoom(1280, 720), "unmeasured room uses valid startup bounds");
        Check(ViewerModePolicy.Room(20000, 20000, -40) == new ViewerViewportRoom(16384, 16384), "room remains within protocol bounds");
        Check(ViewerModePolicy.Room(10, 10, 32) == new ViewerViewportRoom(10, 1), "a temporarily collapsed canvas cannot emit a negative height");

        Check(ViewerModePolicy.Room(1200, 900, 0) == new ViewerViewportRoom(1200, 900),
            "seamless reserves the entire client area for the remote app title and content");
        var hit = Wire.Decode<RemotePointer>("""{"x":0.5,"y":0.04,"inside":true,"seen":6,"windowID":7,"titlebarHit":"text"}"""u8)!;
        TitlebarTarget Target(RemotePointer sample, uint window = 7, long seen = 6, int delay = 0, double x = .5) =>
            TitlebarHitTest.At(sample, window, seen, sample.ReceivedAt + delay, new(x, .04), 1920, 1080);
        Check(Target(hit) == TitlebarTarget.Text && Target(hit with { TitlebarHit = "control" }) == TitlebarTarget.Control,
            "a Mac search field or menu item retains the remote gesture");
        var background = hit with { TitlebarHit = "background" };
        Check(Target(background) == TitlebarTarget.Background &&
            Target(background, window: 8) == TitlebarTarget.Unknown && Target(background, seen: 7) == TitlebarTarget.Unknown &&
            Target(background, delay: 501) == TitlebarTarget.Unknown && Target(background, x: .501) == TitlebarTarget.Unknown &&
            Target(background with { Inside = false }) == TitlebarTarget.Unknown &&
            Target(background with { Seen = null }) == TitlebarTarget.Unknown &&
            Target(background with { TitlebarHit = null }) == TitlebarTarget.Unknown &&
            Target(new RemotePointer(.5, .04, true, 6)) == TitlebarTarget.Unknown,
            "only an acknowledged recent hit at the pressed point of the selected window can start a local move");
        foreach (var size in Enum.GetValues<ViewerPictureSize>())
        foreach (double dpi in new[] { 1d, 1.5d, 2d })
        {
            var center = ViewerCursorGeometry.ToStage(new(.5, .5), 800, 600, 1600, 900, size, dpi);
            Check(center is { X: 400, Y: 300 }, "remote cursor center follows picture size and DPI");
            var normalized = new global::Windows.Foundation.Point(.45, .4);
            var drawn = ViewerCursorGeometry.ToStage(normalized, 800, 600, 1600, 900, size, dpi);
            Check(drawn is { } visible && ViewerGeometry.MapPointer(visible, 800, 600, 1600, 900, size, dpi, false) is { } mapped &&
                Math.Abs(mapped.X - normalized.X) < 1e-9 && Math.Abs(mapped.Y - normalized.Y) < 1e-9,
                "host pointer drawing is the inverse of forwarded input across picture modes");
        }
        Check(ViewerCursorGeometry.ToStage(new(0, .5), 800, 600, 1600, 900, ViewerPictureSize.Fill, 1) is null,
            "a host pointer in a cropped picture edge stays outside the viewport");
        Check(ViewerCursorGeometry.ToStage(new(double.NaN, .5), 800, 600, 1600, 900, ViewerPictureSize.Fit, 1) is null &&
            ViewerCursorGeometry.ToStage(new(.5, .5), 800, 600, 1600, 900, ViewerPictureSize.Fit, 0) is null,
            "invalid cursor positions and DPI cannot reach layout");
        Check(ViewerCursorPolicy.ShouldAcceptHostPosition(0, 4, 4),
            "acknowledged host positions remain cached while the local pointer controls the stream");
        Check(ViewerCursorPolicy.UsesHostCursor(SourceKind.Desktop, true) &&
            !ViewerCursorPolicy.UsesHostCursor(SourceKind.Desktop, false) &&
            ViewerCursorPolicy.UsesHostCursor(SourceKind.Window, true) &&
            !ViewerCursorPolicy.UsesHostCursor(SourceKind.Window, false) &&
            ViewerCursorPolicy.UsesHostCursor(SourceKind.Window, true, false) &&
            ViewerCursorPolicy.UsesHostCursor(SourceKind.Window, false, false) &&
            ViewerCursorPolicy.UsesHostCursor(SourceKind.Desktop, false, false) &&
            !ViewerCursorPolicy.UsesHostCursor(SourceKind.None, false),
            "interactive streams show the host cursor only over the picture and monitoring retains the host pointer");
        Check(!ViewerCursorPolicy.ShouldAcceptHostPosition(1, 4, 4) &&
            !ViewerCursorPolicy.ShouldAcceptHostPosition(0, 3, 4),
            "host pointer telemetry stays suppressed during a held drag and until it acknowledges current input");
        Check(!ViewerCursorGeometry.ContainsPicturePoint(new(400, 20), 800, 600, 1600, 900, ViewerPictureSize.Fit, 1, true, false) &&
            ViewerCursorGeometry.ContainsPicturePoint(new(400, 300), 800, 600, 1600, 900, ViewerPictureSize.Fit, 1, true, false),
            "letterbox bars stay outside direct stream hover");
        Check(!ViewerCursorGeometry.ContainsPicturePoint(new(1, 76), 800, 600, 1600, 900, ViewerPictureSize.Fit, 1, true, false) &&
            ViewerCursorGeometry.ContainsPicturePoint(new(25, 76), 800, 600, 1600, 900, ViewerPictureSize.Fit, 1, true, false),
            "cropped app corners stay outside direct stream hover");
        using (var viewportPayload = JsonDocument.Parse(ViewerCommands.Viewport(new ViewerViewport(800, 600, LocalCursor: true)).Payload))
            Check(viewportPayload.RootElement.GetProperty("localCursor").GetBoolean(),
                "the viewport retains the compatible local-cursor flag for older hosts");
        var cursorPayload = new byte[17];
        System.Buffers.Binary.BinaryPrimitives.WriteSingleBigEndian(cursorPayload, 1);
        System.Buffers.Binary.BinaryPrimitives.WriteSingleBigEndian(cursorPayload.AsSpan(4), 7);
        System.Buffers.Binary.BinaryPrimitives.WriteSingleBigEndian(cursorPayload.AsSpan(8), 24);
        System.Buffers.Binary.BinaryPrimitives.WriteSingleBigEndian(cursorPayload.AsSpan(12), 32);
        Check(ViewerCommands.Cursor(cursorPayload) is { HotspotX: 1, HotspotY: 7, Width: 24, Height: 32 },
            "host hotspot coordinates are preserved as direct top-left offsets, matching the upstream client");
        var cursor = new RemoteCursor(1, 2, 24, 32, [1]);
        Check(ViewerCursorGeometry.ValidShape(cursor), "a host cursor carries its point size and hotspot");
        Check(!ViewerCursorGeometry.ValidShape(cursor with { HotspotX = double.NaN }) &&
            !ViewerCursorGeometry.ValidShape(cursor with { HotspotY = -1 }) &&
            !ViewerCursorGeometry.ValidShape(cursor with { Width = double.PositiveInfinity }) &&
            !ViewerCursorGeometry.ValidShape(cursor with { Width = 513 }) &&
            !ViewerCursorGeometry.ValidShape(cursor with { Image = new byte[524289] }),
            "cursor decoding has bounded logical dimensions, hotspots, and payload memory");

        Check(ViewerCornerMaskGeometry.ShouldMaskSource(SourceKind.Window, 1600, 900) &&
            !ViewerCornerMaskGeometry.ShouldMaskSource(SourceKind.Desktop, 1600, 900) &&
            !ViewerCornerMaskGeometry.ShouldMaskSource(SourceKind.Window, 0, 900),
            "rounded content masks apply to a live app window and stay disabled for desktops or empty streams");
        Check(!ViewerCornerMaskGeometry.ShouldFillCorners(false, SourceKind.Window, 1600, 900) &&
            ViewerCornerMaskGeometry.ShouldFillCorners(true, SourceKind.Window, 1600, 900) &&
            !ViewerCornerMaskGeometry.ShouldFillCorners(true, SourceKind.Desktop, 1600, 900),
            "regular app viewing crops source corners while seamless viewing can join them to the title strip");
        var fitMask = ViewerCornerMaskGeometry.ForPicture(800, 600, 1600, 900, ViewerPictureSize.Fit, 1, false);
        Check(fitMask is { Left: 0, Top: 75, Right: 800, Bottom: 525,
                TopLeftRadius: 24, TopRightRadius: 24, BottomRightRadius: 24, BottomLeftRadius: 24 },
            "Fit clips the centered picture edge bounds and keeps all four source corners rounded");
        var actualMask = ViewerCornerMaskGeometry.ForPicture(800, 450, 1600, 900, ViewerPictureSize.ActualPixels, 2, false);
        Check(actualMask is { Left: 0, Top: 0, Right: 800, Bottom: 450,
                TopLeftRadius: 24, TopRightRadius: 24, BottomRightRadius: 24, BottomLeftRadius: 24 },
            "Actual pixels clips the scaled picture edge bounds without adding a stage offset");
        var fillMask = ViewerCornerMaskGeometry.ForPicture(800, 600, 1600, 900, ViewerPictureSize.Fill, 1, false);
        Check(fillMask is { Left: < -130, Right: > 930, Top: 0, Bottom: 600,
                TopLeftRadius: 0, TopRightRadius: 0, BottomRightRadius: 0, BottomLeftRadius: 0 },
            "centered Fill keeps its crop offsets and rounds no source corner hidden by the crop");
        var leadingFillMask = ViewerCornerMaskGeometry.ForPicture(800, 600, 1600, 900, ViewerPictureSize.Fill, 1, true);
        Check(leadingFillMask is { Left: 0, Top: 0, Right: > 1060, Bottom: 600,
                TopLeftRadius: 24, TopRightRadius: 0, BottomRightRadius: 0, BottomLeftRadius: 24 },
            "seamless leading Fill rounds only the visible left corners and preserves the cropped right edge");
        var resizedLeadingMask = ViewerCornerMaskGeometry.ForPicture(1000, 500, 1600, 900, ViewerPictureSize.Fill, 1, true);
        Check(resizedLeadingMask is { Left: 0, Top: 0, Right: 1000, Bottom: 562.5,
                TopLeftRadius: 24, TopRightRadius: 24, BottomRightRadius: 0, BottomLeftRadius: 0 },
            "resizing recomputes the visible top corners when Fill crops the lower edge");
        var partialCropMask = ViewerCornerMaskGeometry.ForPicture(800, 600, 810, 600, ViewerPictureSize.Fill, 1, false);
        Check(partialCropMask is { Left: -5, Right: 805, TopLeftRadius: 24, TopRightRadius: 24,
                BottomRightRadius: 24, BottomLeftRadius: 24 },
            "rounded corners remain clipped when a small centered crop cuts through their outer arcs");

        var schedule = new ViewerViewportSchedule();
        Check(schedule.Request(1000) && schedule.DueAt == 1080, "the first resize schedules a bounded update");
        Check(!schedule.Request(1010) && !schedule.Request(1070) && schedule.DueAt == 1080,
            "continuous dragging cannot postpone the first viewport indefinitely");
        schedule.BeginDelivery();
        var latest = new ViewerViewport(900, 148, Scale: 1, Room: new(900, 148));
        Check(schedule.HasChanged(latest), "the newest measured canvas is sent after coalescing");
        Check(schedule.Request(1250) && schedule.DueAt == 1330 && schedule.HasChanged(latest),
            "a dropped bounded-queue update remains pending for retry");
        schedule.BeginDelivery(); schedule.Acknowledge(latest);
        Check(!schedule.HasChanged(latest), "identical viewports do not restart host capture");
        schedule.SourceChanged();
        Check(schedule.HasChanged(latest) && schedule.LastSent == latest, "repeat the size for a new source while preserving compact view state");
        schedule.Acknowledge(latest);
        Check(schedule.Request(1510) && schedule.DueAt == 1590 &&
            schedule.HasChanged(latest with { Width = 1000 }), "a final resize remains deliverable after an earlier update");
        schedule.Reset();
        Check(schedule.LastSent is null && schedule.DueAt is null && schedule.HasChanged(latest),
            "reconnecting forgets the prior session viewport");

        var topLeft = ViewerGeometry.MapPointer(new(0, 0), 640, 360, 1280, 720, ViewerPictureSize.Fill, 1, false);
        var bottomRight = ViewerGeometry.MapPointer(new(640, 360), 640, 360, 1280, 720, ViewerPictureSize.Fill, 1, false);
        Check(topLeft is { X: 0, Y: 0 } && bottomRight is { X: 1, Y: 1 }, "a matching resized host fills the canvas with exact corner input");
        var croppedLeft = ViewerGeometry.MapPointer(new(0, 300), 800, 600, 1600, 900, ViewerPictureSize.Fill, 1, false);
        var croppedRight = ViewerGeometry.MapPointer(new(800, 300), 800, 600, 1600, 900, ViewerPictureSize.Fill, 1, false);
        Check(croppedLeft is { } left && croppedRight is { } right && Math.Abs(left.X - .125) < 1e-9 &&
            Math.Abs(right.X - .875) < 1e-9 && left.Y == .5 && right.Y == .5,
            "a host minimum-size mismatch crops proportionally while input follows visible content");
        var seamlessLeft = ViewerGeometry.MapPointer(new(0, 0), 800, 600, 1600, 900, ViewerPictureSize.Fill, 1, false, true);
        var seamlessRight = ViewerGeometry.MapPointer(new(800, 600), 800, 600, 1600, 900, ViewerPictureSize.Fill, 1, false, true);
        Check(seamlessLeft is { X: 0, Y: 0 } && seamlessRight is { } leadingRight && Math.Abs(leadingRight.X - .75) < 1e-9 && leadingRight.Y == 1,
            "seamless horizontal cropping keeps the host title bar controls at the leading edge");
        var seamlessBottom = ViewerGeometry.MapPointer(new(1200, 400), 1200, 400, 1600, 900, ViewerPictureSize.Fill, 1, false, true);
        Check(seamlessBottom is { X: 1 } bottom && Math.Abs(bottom.Y - 400d / 675) < 1e-6,
            $"seamless vertical cropping preserves the complete top of the Mac window (actual {seamlessBottom?.X}, {seamlessBottom?.Y})");
        foreach (var bounds in new[] { (Width: 800d, Height: 600d), (Width: 1200d, Height: 400d) })
        foreach (double dpi in new[] { 1d, 1.5d, 2d })
        {
            var titleControl = new global::Windows.Foundation.Point(.03, .02);
            var drawn = ViewerCursorGeometry.ToStage(titleControl, bounds.Width, bounds.Height, 1600, 900, ViewerPictureSize.Fill, dpi, true);
            Check(drawn is { } visible && ViewerGeometry.MapPointer(visible, bounds.Width, bounds.Height, 1600, 900, ViewerPictureSize.Fill, dpi, false, true) is { } mapped &&
                Math.Abs(mapped.X - titleControl.X) < 1e-9 && Math.Abs(mapped.Y - titleControl.Y) < 1e-9,
                "seamless title bar input and cursor positions stay inverse across crop axes and DPI");
        }
        Check(ViewerCursorGeometry.ToStage(new(.99, .5), 800, 600, 1600, 900, ViewerPictureSize.Fill, 1, true) is null &&
            ViewerCursorGeometry.ToStage(new(.5, .99), 1200, 400, 1600, 900, ViewerPictureSize.Fill, 1, true) is null,
            "seamless remote pointers outside the visible trailing crop remain hidden");
        Check(ViewerGeometry.MapPointer(new(double.NaN, 0), 800, 600, 1600, 900, ViewerPictureSize.Fill, 1, false) is null,
            "invalid pointer coordinates cannot reach the host");
    }
}
