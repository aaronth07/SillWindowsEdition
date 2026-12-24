using System.Security.Cryptography;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Sill.Windows.Protocol;

namespace Sill.Windows.Viewer;

internal sealed partial class ViewerWindow
{
    private readonly ViewerPen pen = new();
    private readonly ViewerPenRouting penRouting = new();
    private readonly ToggleSwitch penPressure = new() { Header = "Pen pressure and tilt", IsOn = false,
        Visibility = Visibility.Collapsed };
    private bool loadingPenPreference;

    private bool HasPenPairing
    {
        get
        {
            try { return TryReadPort(out int number) && client.IsPaired(address.Text, number); }
            catch (ArgumentException) { return false; }
        }
    }

    private bool PairedPenEnabled => HasPenPairing && TryReadPort(out int number) && client.PenPressureEnabled(address.Text, number);

    private void ConfigurePenPreference()
    {
        penPressure.Toggled += (_, _) =>
        {
            if (loadingPenPreference) return;
            ReleasePenInput();
            try
            {
                if (TryReadPort(out int number)) client.SetPenPressureEnabled(address.Text, number, penPressure.IsOn);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException)
            {
                RefreshPenControls();
                status.Text = "Windows could not save the pen input setting for this computer.";
            }
        };
    }

    private void RefreshPenControls()
    {
        loadingPenPreference = true;
        try { penPressure.IsOn = PairedPenEnabled; }
        finally { loadingPenPreference = false; }
        penPressure.Visibility = ViewerPen.Supported(currentCatalog) ? Visibility.Visible : Visibility.Collapsed;
        penPressure.IsEnabled = controlHost.IsOn && !locked && outbound is not null && HasPenPairing;
    }

    private bool CanForwardPen => CanControl && !windowClosed && sourceRequest is null && !PictureResetIsPending &&
        session is { IsCancellationRequested: false } && PairedPenEnabled && ViewerPen.Supported(currentCatalog) &&
        SourceChoice.Parse(currentCatalog!.Active) is { Kind: not SourceKind.None } active &&
        (Volatile.Read(ref latestCatalog) is not { } next ||
            next.Locked != true && ViewerPen.Supported(next) && SourceChoice.Parse(next.Active) == active);

    private bool SendPen(PenInput input) => Queue(MessageKind.Pen, input.Encode(), false);

    private ViewerPenReading? PenReading(PointerPoint point, bool clamp)
    {
        if (Position(point.Position, clamp) is not { } position) return null;
        var properties = point.Properties;
        return new(position.X, position.Y, properties.Pressure, properties.XTilt, properties.YTilt,
            point.Timestamp, point.IsInContact);
    }

    // Return true for pen events handled by the pen protocol, including denied or canceled contact.
    // The existing mouse path remains responsible for legacy peers and the disabled preference.
    private bool HandlePen(PointerRoutedEventArgs args, PenPhase phase)
    {
        if (args.Pointer.PointerDeviceType != PointerDeviceType.Pen) return false;
        uint pointer = args.Pointer.PointerId;
        var point = args.GetCurrentPoint(stage);
        bool suppressed = penRouting.SuppressedContact == pointer && phase != PenPhase.Down;
        if (!penRouting.UsePen(pointer, phase, point.IsInContact, penPressure.IsOn, ViewerPen.Supported(currentCatalog))) return false;
        args.Handled = true;
        if (suppressed) return true;
        if (!CanForwardPen || finderDrag is not null || heldButtons.Count > 0)
        {
            ReleasePenInput();
            if (point.IsInContact) penRouting.Suppress(pointer);
            return true;
        }
        if (pen.IsDown && pen.PointerId != pointer && phase != PenPhase.Down) return true;
        switch (phase)
        {
            case PenPhase.Down:
                // Barrel-button changes may raise pressed/released while the tip stays down.
                if (pen.IsDown && pen.PointerId == pointer) break;
                if (pen.IsDown) ReleasePenInput();
                // Capture before sending a down, so capture failure cannot strand the remote button.
                if (PenReading(point, false) is { } down && stage.CapturePointer(args.Pointer))
                {
                    if (!pen.Down(pointer, down, SendPen)) stage.ReleasePointerCapture(args.Pointer);
                }
                else
                {
                    pen.Leave(pointer, SendPen);
                    penRouting.Suppress(pointer);
                }
                break;
            case PenPhase.Move:
                if (pen.IsDown)
                {
                    if (!point.IsInContact) { ReleasePenInput(); break; }
                    pen.Move(pointer, ReadPenHistory(args), SendPen);
                }
                else if (!point.IsInContact)
                {
                    if (PenReading(point, false) is { } hover) pen.Hover(pointer, hover, SendPen);
                    else pen.Leave(pointer, SendPen);
                }
                break;
            case PenPhase.Up:
                if (point.IsInContact) break;
                pen.Move(pointer, ReadPenHistory(args), SendPen);
                if (PenReading(point, true) is { } up) pen.Up(pointer, up, SendPen);
                else ReleasePenInput();
                if (Position(point.Position, false) is null) pen.Leave(pointer, SendPen);
                stage.ReleasePointerCapture(args.Pointer);
                break;
            case PenPhase.Leave:
                pen.Leave(pointer, SendPen);
                break;
        }
        return true;
    }

    private IEnumerable<ViewerPenReading> ReadPenHistory(PointerRoutedEventArgs args)
    {
        foreach (var point in args.GetIntermediatePoints(stage))
            if (PenReading(point, true) is { } reading) yield return reading;
    }

    private bool HandlePenCaptureLost(PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType != PointerDeviceType.Pen) return false;
        uint pointer = args.Pointer.PointerId;
        if (pen.PointerId != pointer && penRouting.SuppressedContact != pointer) return false;
        // A normal up also raises capture lost. Keep its hover proximity until exit.
        if (pen.IsDown) ReleasePenInput();
        return true;
    }

    private void ReleasePenInput()
    {
        if (pen.IsDown) penRouting.Suppress(pen.PointerId);
        pen.Reset(SendPen);
    }
}
