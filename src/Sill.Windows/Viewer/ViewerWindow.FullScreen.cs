using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Sill.Windows.Protocol;
using Windows.Foundation;
using Windows.UI.ViewManagement;

namespace Sill.Windows.Viewer;

internal sealed partial class ViewerWindow
{
    private readonly record struct DesktopFrame(double CenterX, double CenterY, double Width);
    private DesktopFrame fullScreenStart;
    private long fullScreenStartTime;
    private CompositeTransform? fullScreenTransform;
    private UIElement[] fullScreenFadingControls = [];

    // Use the picture itself, including the off-screen part of a cropped desktop.
    // The presenter can change both the client origin and the rasterization scale.
    private DesktopFrame? DesktopPictureOnScreen(out Point center)
    {
        center = default;
        if (PictureResetIsPending || currentCatalog is not { AllowsInput: true } || isSeamless ||
            regularControls is not null || sources.SelectedItem is not SourceRow { Source.Kind: SourceKind.Desktop } ||
            canvasBorder.Visibility != Visibility.Visible || stage.XamlRoot is not { } root) return null;
        double dpi = root.RasterizationScale;
        var screen = new CursorPoint();
        if (!ScreenToClient(WindowHandle, ref screen) ||
            ViewerCornerMaskGeometry.ForPicture(stage.ActualWidth, stage.ActualHeight, imageWidth, imageHeight,
                EffectivePictureSize, dpi, false) is not { } pictureBounds) return null;

        center = stage.TransformToVisual(canvasBorder).TransformPoint(
            new Point((pictureBounds.Left + pictureBounds.Right) / 2, (pictureBounds.Top + pictureBounds.Bottom) / 2));
        var offset = canvasBorder.ActualOffset;
        return new((offset.X + center.X) * dpi - screen.X, (offset.Y + center.Y) * dpi - screen.Y,
            (pictureBounds.Right - pictureBounds.Left) * dpi);
    }

    private bool PrepareFullScreenTransition()
    {
        // Read the current transform before cancelling so a second F11 reverses in place.
        var previous = DesktopPictureOnScreen(out _);
        if (previous is { } frame && fullScreenTransform is { } transform)
        {
            double dpi = canvasBorder.XamlRoot.RasterizationScale;
            previous = new(frame.CenterX + transform.TranslateX * dpi, frame.CenterY + transform.TranslateY * dpi,
                frame.Width * transform.ScaleX);
        }
        StopFullScreenTransition();
        fullScreenStart = previous.GetValueOrDefault();
        return previous.HasValue;
    }

    private void PlayFullScreenTransition()
    {
        if (accessibilitySettings.HighContrast || !new UISettings().AnimationsEnabled) return;
        BeginFullScreenTransition();
        fullScreenStartTime = Stopwatch.GetTimestamp();
        if (fullScreenTransform is not null) CompositionTarget.Rendering += RenderFullScreenTransition;
    }

    private void BeginFullScreenTransition()
    {
        interfaceRoot.UpdateLayout();
        fullScreenFadingControls = isFullScreen ? [exitFullScreen] :
            interfaceRoot.Children.Where(child => child != canvasBorder && child != fileCard && child != recordingStopOverlay &&
                child.Visibility == Visibility.Visible && child.Opacity == 1).ToArray();
        fullScreenTransform = new CompositeTransform();
        canvasBorder.RenderTransform = fullScreenTransform;
        SetFullScreenProgress(0);
    }

    private void RenderFullScreenTransition(object? sender, object args) =>
        SetFullScreenProgress(Stopwatch.GetElapsedTime(fullScreenStartTime).TotalMilliseconds / 230);

    private void SetFullScreenProgress(double progress)
    {
        if (fullScreenTransform is not { } transform) return;
        if (progress >= 1 || DesktopPictureOnScreen(out var center) is not { } target)
        {
            StopFullScreenTransition();
            return;
        }

        // Keep layout and the remote viewport at the destination size. A XAML transform
        // moves video, cursor and hit testing together, including on swap-chain panels.
        double remaining = Math.Pow(1 - progress, 3);
        double dpi = canvasBorder.XamlRoot.RasterizationScale;
        transform.CenterX = center.X;
        transform.CenterY = center.Y;
        transform.ScaleX = transform.ScaleY = 1 + (fullScreenStart.Width / target.Width - 1) * remaining;
        transform.TranslateX = (fullScreenStart.CenterX - target.CenterX) / dpi * remaining;
        transform.TranslateY = (fullScreenStart.CenterY - target.CenterY) / dpi * remaining;
        foreach (var control in fullScreenFadingControls) control.Opacity = 1 - remaining;
    }

    private void StopFullScreenTransition()
    {
        if (fullScreenTransform is null) return;
        CompositionTarget.Rendering -= RenderFullScreenTransition;
        fullScreenTransform = null;
        canvasBorder.ClearValue(UIElement.RenderTransformProperty);
        foreach (var control in fullScreenFadingControls) control.Opacity = 1;
        fullScreenFadingControls = [];
    }
}
