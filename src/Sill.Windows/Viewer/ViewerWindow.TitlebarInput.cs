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

    private bool CanUseTitlebarInput => isSeamless && !HasSeamlessTitleStrip && CanControl &&
        !windowClosed && sourceRequest is null && session is { IsCancellationRequested: false } &&
        Volatile.Read(ref pictureResetPending) == 0;

    private bool IsCurrentTitlebarWindow(uint window)
    {
        if (!CanUseTitlebarInput || sources.SelectedItem is not SourceRow { Source.Kind: SourceKind.Window } row ||
            row.Source.Id != window || currentCatalog is not { } catalog || SourceChoice.Parse(catalog.Active) != row.Source) return false;
        return Volatile.Read(ref latestCatalog) is not { } next || next.Locked != true && SourceChoice.Parse(next.Active) == row.Source;
    }

    private TitlebarTarget TitlebarTargetAt(Point point)
    {
        if (titlebarPointer?.WindowID is not { } window || !IsCurrentTitlebarWindow(window) || Position(point, false) is not { } position)
            return TitlebarTarget.Unknown;
        return TitlebarHitTest.At(titlebarPointer, window, Volatile.Read(ref sentInputCount), Environment.TickCount64,
            position, imageWidth, imageHeight);
    }

    // The original press owns the gesture until release, even if a later AX reply changes the target.
    internal bool PressStreamPointer(string button, Point point, uint pointerId, bool mouse, ulong modifiers, Func<bool> capture)
    {
        var target = button == "left" && mouse ? TitlebarTargetAt(point) : TitlebarTarget.Unknown;
        if (target == TitlebarTarget.Background && modifiers == 0 && heldButtons.Count == 0 && titlebarPress is null &&
            titlebarPointer?.WindowID is { } window && capture())
        {
            titlebarPress = (pointerId, window, point);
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
            if (target == TitlebarTarget.Background) return StreamDrag.MoveWindow;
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
                Pointer("leftUp", point, false, true);
            return true;
        }
        if (!heldButtons.Remove(button)) return false;
        // Deliver the selection endpoint even when the final mouse move was coalesced.
        if (point != lastDragPoint) Pointer("move", point, false, true);
        Pointer(button + "Up", point, false, true);
        return true;
    }
}
