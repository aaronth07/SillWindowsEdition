using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Sill.Windows.Protocol;
using Windows.Foundation;

namespace Sill.Windows.Viewer;

internal sealed class TouchStroke
{
    internal const int LandingWindow = 150;
    private readonly Dictionary<uint, (Point Start, Point Now)> contacts = [];
    private long firstDown;
    private bool finished, movedBeforeThird;
    internal int Count => contacts.Count;
    internal bool Single => !finished && Count == 1;
    internal bool Scrolling => !finished && Count == 2;
    internal Point Origin => contacts.Values.First().Start;
    internal uint First => contacts.Keys.First();
    internal bool Contains(uint id) => contacts.ContainsKey(id);

    internal void Down(uint id, Point point, long time)
    {
        if (Count == 0) { firstDown = time; finished = movedBeforeThird = false; }
        contacts[id] = (point, point);
        if (Count > 4 || Count == 3 && (movedBeforeThird || time - firstDown > LandingWindow)) finished = true;
        if (Count == 3 && !finished)
        {
            foreach (var (key, finger) in contacts)
                contacts[key] = (finger.Now, finger.Now);
        }
    }

    internal Point Move(uint id, Point point)
    {
        var (start, previous) = contacts[id];
        if (Count < 3 && Distance(start, point) >= 24) movedBeforeThird = true;
        contacts[id] = (start, point);
        return previous;
    }

    internal (string Gesture, int Fingers)? Up(uint id, Point point)
    {
        Move(id, point);
        var result = !finished && Count is 3 or 4 ? Recognize() : null;
        finished = true;
        contacts.Remove(id);
        return result;
    }

    internal void Clear() => contacts.Clear();

    internal static double Distance(Point a, Point b) => double.Hypot(a.X - b.X, a.Y - b.Y);

    private (string Gesture, int Fingers)? Recognize()
    {
        // A resting thumb contributes neither motion nor radius.
        var fingers = contacts.Values.Where((f, i) => i < 3 || Distance(f.Start, f.Now) >= 24).ToArray();
        Point start = new(fingers.Average(f => f.Start.X), fingers.Average(f => f.Start.Y));
        Point end = new(fingers.Average(f => f.Now.X), fingers.Average(f => f.Now.Y));
        double dx = end.X - start.X, dy = end.Y - start.Y;
        bool horizontal = Math.Abs(dx) > Math.Abs(dy);
        double major = horizontal ? dx : dy, minor = horizontal ? dy : dx;
        if (Distance(start, end) >= 40 && Math.Abs(major) >= 1.3 * Math.Abs(minor) &&
            fingers.All(f => (horizontal ? f.Now.X - f.Start.X : f.Now.Y - f.Start.Y) / major >= .5))
            return (horizontal ? dx < 0 ? "swipeLeft" : "swipeRight" : dy < 0 ? "swipeUp" : "swipeDown", fingers.Length);
        double radius = fingers.Sum(f => Distance(start, f.Start));
        if (radius == 0) return null;
        double ratio = fingers.Sum(f => Distance(end, f.Now)) / radius;
        if (ratio <= .75) return ("pinch", fingers.Length);
        if (ratio >= 1.25) return ("spread", fingers.Length);
        return null;
    }
}

internal sealed partial class ViewerWindow
{
    private readonly TouchStroke touch = new();
    private readonly DispatcherTimer touchDelay = new() { Interval = TimeSpan.FromMilliseconds(TouchStroke.LandingWindow) };
    private bool touchDragging;
    private bool CanForwardTouch => CanControl && !windowClosed && sourceRequest is null && !PictureResetIsPending &&
        !pen.IsDown && finderDrag is null && titlebarPress is null && session is { IsCancellationRequested: false };

    private void BeginTouchDrag()
    {
        touchDelay.Stop();
        if (touch.Single && !touchDragging && CanForwardTouch && heldButtons.Count == 0)
            touchDragging = PressStreamPointer("left", touch.Origin, touch.First, false, 0, () => true);
    }

    private void CancelTouch()
    {
        touchDelay.Stop();
        touch.Clear();
        touchDragging = false;
    }

    private bool HandleTouchLost(PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType != PointerDeviceType.Touch) return false;
        if (touch.Contains(args.Pointer.PointerId)) ReleaseInput();
        return true;
    }

    private bool HandleTouch(PointerRoutedEventArgs args, PenPhase phase)
    {
        if (args.Pointer.PointerDeviceType != PointerDeviceType.Touch) return false;
        uint id = args.Pointer.PointerId;
        var point = args.GetCurrentPoint(stage).Position;
        if (phase == PenPhase.Down)
        {
            if (!CanForwardTouch || heldButtons.Count > 0 || touchDragging || Position(point, false) is null) return true;
            if (!stage.CapturePointer(args.Pointer)) { ReleaseInput(); return true; }
            ReleasePenInput();
            touch.Down(id, point, Environment.TickCount64);
            if (touch.Single) touchDelay.Start();
            else touchDelay.Stop();
            args.Handled = true;
            return true;
        }
        if (!touch.Contains(id)) return true;
        args.Handled = true;
        if (!CanForwardTouch) { ReleaseInput(); return true; }
        lastPointer = point;
        if (phase == PenPhase.Move)
        {
            var previous = touch.Move(id, point);
            if (touch.Single && !touchDragging && TouchStroke.Distance(point, touch.Origin) >= 24) BeginTouchDrag();
            if (touchDragging) MoveStreamPointer(id, point, true);
            else if (touch.Scrolling && Position(previous, true) is { } from && Position(point, true) is { } to &&
                Position(touch.Origin, true) is { } anchor)
            {
                // Each event moves one of the two fingers, so the centroid moves half as far.
                double factor = reverseScroll.IsOn ? -.5 : .5;
                double dx = (to.X - from.X) * factor, dy = (to.Y - from.Y) * factor;
                if (dx != 0 || dy != 0)
                    Queue(MessageKind.Input, ViewerCommands.Scroll(anchor.X, anchor.Y, dx, dy).Payload, true);
            }
            return true;
        }
        if (touch.Single) BeginTouchDrag();
        var action = touch.Up(id, point);
        if (touchDragging) { ReleaseStreamPointer("left", point, id); touchDragging = false; }
        if (action is { } command && currentCatalog?.Gestures >= 1 && heldButtons.Count == 0 && heldKeys.Count == 0)
            Queue(MessageKind.Gesture, ViewerCommands.Gesture(command.Gesture, command.Fingers).Payload, false);
        stage.ReleasePointerCapture(args.Pointer);
        if (touch.Count == 0) RevealFloatingTouchControls();
        return true;
    }
}
