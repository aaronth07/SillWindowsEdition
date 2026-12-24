using Sill.Windows.Protocol;
using Windows.Foundation;

namespace Sill.Windows.Viewer;

internal enum TitlebarTarget { Unknown, Text, Control, Background, File }
internal enum StreamDrag { Remote, Pending, MoveWindow, Canceled }

internal static class TitlebarHitTest
{
    internal static TitlebarTarget At(RemotePointer? sample, uint window, long inputCount, long now,
        Point position, int width, int height)
    {
        if (sample is not { Inside: true, X: { } x, Y: { } y } || sample.WindowID != window || window == 0 ||
            sample.Seen != inputCount || now - sample.ReceivedAt is < 0 or > 500 || width <= 0 || height <= 0 ||
            !double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(position.X) || !double.IsFinite(position.Y) ||
            x is < 0 or > 1 || y is < 0 or > 1 || Math.Abs(position.X - x) * width > 1 ||
            Math.Abs(position.Y - y) * height > 1) return TitlebarTarget.Unknown;
        return sample.TitlebarHit switch
        {
            "text" => TitlebarTarget.Text,
            "control" => TitlebarTarget.Control,
            "background" => TitlebarTarget.Background,
            "file" => TitlebarTarget.File,
            _ => TitlebarTarget.Unknown
        };
    }
}

internal sealed partial class ViewerWindow
{
    private RemotePointer? titlebarPointer;
    private (uint Pointer, uint Window, Point Start)? titlebarPress;
    private Point lastDragPoint;
    private bool selectingTitlebarText;

    private bool CanUseTitlebarInput => isSeamless && !HasSeamlessTitleStrip && !locked &&
        imageWidth > 0 && imageHeight > 0 && !windowClosed && sourceRequest is null &&
        session is { IsCancellationRequested: false } &&
        Volatile.Read(ref pictureResetPending) == 0;

    private bool IsCurrentTitlebarWindow(uint window)
    {
        if (!CanUseTitlebarInput || sources.SelectedItem is not SourceRow { Source.Kind: SourceKind.Window } row ||
            row.Source.Id != window || currentCatalog is not { } catalog || SourceChoice.Parse(catalog.Active) != row.Source) return false;
        return Volatile.Read(ref latestCatalog) is not { } next || next.AllowsInput && SourceChoice.Parse(next.Active) == row.Source;
    }

    private TitlebarTarget TitlebarTargetAt(Point point)
    {
        if (titlebarPointer?.WindowID is not { } window || !IsCurrentTitlebarWindow(window) || Position(point, false) is not { } position)
            return TitlebarTarget.Unknown;
        return TitlebarHitTest.At(titlebarPointer, window, Volatile.Read(ref sentInputCount), Environment.TickCount64,
            position, imageWidth, imageHeight);
    }

    // Unmodified Sill has no accessibility hit test. Only reserve empty space
    // in the Mac title bar. Buttons, fields, files and modified drags stay remote.
    private bool IsLocalTitlebarDrag(uint window, Point point, TitlebarTarget target)
    {
        if (!IsCurrentTitlebarWindow(window)) return false;
        if (target != TitlebarTarget.Unknown) return target == TitlebarTarget.Background;
        if (currentCatalog is not { } catalog || MacCompatibility.IsWindowsCatalog(catalog) ||
            titlebarBand is not { } band || band.Window != window || Position(point, false) is not { } pos) return false;
        // Text and resize cursors have a central hotspot. Do not take the
        // gesture from a field while the Mac is reporting that shape here.
        if (displayedRemoteCursor is { } cursor && cursor.HotspotX >= cursor.Width * .28 &&
            cursor.HotspotY >= cursor.Height * .28 && titlebarPointer is { Inside: true, X: { } x, Y: { } y } &&
            Math.Abs(pos.X - x) * band.Width < 3 && Math.Abs(pos.Y - y) * band.Height < 3) return false;
        return band.ClearAt(pos);
    }

    // A remote gesture stays remote. A pending local drag can still yield
    // to a precise hit on the original press before crossing the drag threshold.
    internal bool PressStreamPointer(string button, Point point, uint pointerId, bool mouse, ulong modifiers, Func<bool> capture)
    {
        var target = button == "left" && mouse ? TitlebarTargetAt(point) : TitlebarTarget.Unknown;
        if (button == "left" && mouse && modifiers == 0 && heldButtons.Count == 0 && titlebarPress is null &&
            sources.SelectedItem is SourceRow { Source.Kind: SourceKind.Window } row &&
            IsLocalTitlebarDrag(row.Source.Id, point, target) && capture())
        {
            titlebarPress = (pointerId, row.Source.Id, point);
            return true;
        }
        if (!Pointer(button + "Down", point, false)) return false;
        if (button == "left") selectingTitlebarText = target == TitlebarTarget.Text;
        heldButtons.Add(button);
        lastDragPoint = point;
        nextMove = 0;
        capture();
        return true;
    }

    internal StreamDrag MoveStreamPointer(uint pointerId, Point point, bool leftDown)
    {
        if (titlebarPress is { } press && press.Pointer == pointerId)
        {
            if (!leftDown || !IsCurrentTitlebarWindow(press.Window))
            {
                titlebarPress = null;
                return StreamDrag.Canceled;
            }
            if (Math.Abs(point.X - press.Start.X) < 4 && Math.Abs(point.Y - press.Start.Y) < 4) return StreamDrag.Pending;
            titlebarPress = null;
            var target = TitlebarTargetAt(press.Start);
            // Old cursor reports can expire while the user holds the button.
            // Missing metadata must not start a drag on the remote Mac.
            if (target is TitlebarTarget.Background or TitlebarTarget.Unknown) return StreamDrag.MoveWindow;
            if (!Pointer("leftDown", press.Start, false)) return StreamDrag.Canceled;
            selectingTitlebarText = target == TitlebarTarget.Text;
            heldButtons.Add("left");
            lastDragPoint = press.Start;
            nextMove = 0;
        }
        long now = Environment.TickCount64;
        if (now >= nextMove)
        {
            nextMove = now + 16;
            if (Pointer("move", point, true, heldButtons.Count > 0) && heldButtons.Count > 0) lastDragPoint = point;
        }
        return StreamDrag.Remote;
    }

    internal bool ReleaseStreamPointer(string button, Point point, uint pointerId)
    {
        if (button == "left") selectingTitlebarText = false;
        if (button == "left" && titlebarPress is { } press && press.Pointer == pointerId)
        {
            titlebarPress = null;
            if (IsCurrentTitlebarWindow(press.Window) && Pointer("leftDown", press.Start, false))
                Pointer("leftUp", press.Start, false, true);
            return true;
        }
        if (!heldButtons.Remove(button)) return false;
        // Deliver the selection endpoint even when the final mouse move was coalesced.
        if (point != lastDragPoint) Pointer("move", point, false, true);
        Pointer(button + "Up", point, false, true);
        return true;
    }
}
