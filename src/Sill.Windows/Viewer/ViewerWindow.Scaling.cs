using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sill.Windows.Protocol;
using Vortice.Direct2D1;
using Vortice.Direct3D11;

namespace Sill.Windows.Viewer;

internal sealed partial class ViewerWindow
{
    private readonly ComboBox scalingFilter = SettingsControls.DropDown("Scaling filter", ["Automatic", "Nearest neighbor",
        "Linear", "Cubic", "Multisample linear", "Anisotropic", "High-quality cubic"],
        "Choose how this PC resizes the picture. The filter affects the viewer, not the stream sent by the host.",
        ["Let the renderer scale the picture. Direct2D uses linear filtering by default.",
         "Keep pixel edges sharp when enlarging. Diagonal lines can look jagged.",
         "Blend nearby pixels for fast, smooth resizing. Small text may look softer.",
         "Sample more nearby pixels for smoother edges. Uses more GPU time than Linear.",
         "Combine several linear samples to reduce jagged edges as the picture shrinks.",
         "Adjust sampling to the shape of each pixel when the two axes scale differently.",
         "Reduce fine detail in stages before shrinking the picture. Useful for dense text on a smaller screen."]);
    private readonly TextBlock scalingStatus = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private readonly SwapChainPanel scaledPicturePanel = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private Direct2DVideoScaler? scaler;
    private bool scalingUnavailable;
    private bool awaitingFramePresentation;
    private bool PictureResetIsPending => windowClosed || closing || session?.IsCancellationRequested == true || locked ||
        Volatile.Read(ref pictureResetPending) != 0 ||
        Volatile.Read(ref latestCatalog) is { } next && (next.Locked == true || currentCatalog is null ||
            SourceChoice.Parse(next.Active) != SourceChoice.Parse(currentCatalog.Active));
    private bool UsesCustomScaling => !scalingUnavailable && mediaPreferences.Renderer != 1 &&
        (mediaPreferences.Renderer == 2 || mediaPreferences.VSync != 0 || scalingFilter.SelectedIndex is >= 1 and <= 6);
    private ScaleInterpolationMode SelectedInterpolation => scalingFilter.SelectedIndex is >= 1 and <= 6
        ? (ScaleInterpolationMode)(scalingFilter.SelectedIndex - 1) : ScaleInterpolationMode.Linear;

    private void ScalingFilterChanged()
    {
        scalingUnavailable = false;
        scalingStatus.Visibility = Visibility.Collapsed;
        scalingFilter.IsEnabled = mediaPreferences.Renderer != 1;
        if (hdrSurface is not null) hdrSurface.SyncToRefresh = mediaPreferences.VSync == 1;
        if (!UsesCustomScaling)
        {
            ClearScaledPicture();
            if (hdrPanel.Visibility != Visibility.Visible) ShowDecodedSdr();
        }
        if (hdrSurface is not null) hdrSurface.DrawScaled = UsesCustomScaling ? DrawScaledHdr : null;
        if (hdrPanel.Visibility == Visibility.Visible) RedrawHdrPicture();
        else DrawScaledSdr();
    }

    private (int Width, int Height) ScaledPixelSize()
    {
        double fallback = stage.XamlRoot?.RasterizationScale ?? 1;
        double x = scaledPicturePanel.CompositionScaleX > 0 ? scaledPicturePanel.CompositionScaleX : fallback;
        double y = scaledPicturePanel.CompositionScaleY > 0 ? scaledPicturePanel.CompositionScaleY : fallback;
        return (Math.Clamp((int)Math.Round(scaledPicturePanel.Width * x), 1, 16384),
            Math.Clamp((int)Math.Round(scaledPicturePanel.Height * y), 1, 16384));
    }

    private void DrawScaledSdr()
    {
        if (PictureResetIsPending || !presenting && Volatile.Read(ref latestFrame) is not null || !UsesCustomScaling || decodedBitmap is null ||
            !(scaledPicturePanel.Width > 0 && scaledPicturePanel.Height > 0)) return;
        try
        {
            scaler ??= new(scaledPicturePanel);
            scaler.SyncToRefresh = mediaPreferences.VSync == 1;
            var size = ScaledPixelSize();
            RecordFramePresentation(scaler.PresentSdr(decodedBitmap.PixelBuffer, decodedBitmap.PixelWidth, decodedBitmap.PixelHeight, size.Width, size.Height,
                hdrHorizontalSpan, hdrVerticalSpan, isSeamless, SelectedInterpolation));
            scaledPicturePanel.Visibility = Visibility.Visible;
        }
        catch (Exception error) when (IsScalingError(error)) { UseAutomaticScaling(); ShowDecodedSdr(); }
    }

    private bool? DrawScaledHdr(ID3D11Device device, ID3D11Texture2D texture)
    {
        if (!UsesCustomScaling || !(scaledPicturePanel.Width > 0 && scaledPicturePanel.Height > 0)) return null;
        try
        {
            scaler ??= new(scaledPicturePanel);
            scaler.SyncToRefresh = mediaPreferences.VSync == 1;
            var size = ScaledPixelSize();
            bool presented = scaler.PresentHdr(device, texture, imageWidth, imageHeight, size.Width, size.Height,
                hdrHorizontalSpan, hdrVerticalSpan, isSeamless, SelectedInterpolation);
            scaledPicturePanel.Visibility = Visibility.Visible;
            return presented;
        }
        catch (Exception error) when (IsScalingError(error)) { UseAutomaticScaling(); return null; }
    }

    private static bool IsScalingError(Exception error) => HdrViewerSurface.IsGraphicsError(error) ||
        error is OutOfMemoryException or NotSupportedException;

    private void ShowDecodedSdr()
    {
        if (decodedBitmap is null || PictureResetIsPending) return;
        decodedBitmap.Invalidate();
        SetSdrPicture(decodedBitmap);
        RecordFramePresentation(true);
    }

    private void RecordFramePresentation(bool accepted)
    {
        if (!accepted || !awaitingFramePresentation) return;
        awaitingFramePresentation = false;
        presentedFrames++;
    }

    private void RetryPendingPicture()
    {
        if (PictureResetIsPending || Volatile.Read(ref latestFrame) is not null) return;
        if (scaledPicturePanel.Visibility == Visibility.Visible && scaler?.Presentation.IsPending == true)
        {
            try { RecordFramePresentation(scaler.RetryPresent()); }
            catch (Exception error) when (IsScalingError(error))
            {
                UseAutomaticScaling();
                if (hdrPanel.Visibility == Visibility.Visible) RedrawHdrPicture();
                else ShowDecodedSdr();
            }
        }
        else if (hdrPanel.Visibility == Visibility.Visible && hdrSurface?.Presentation.IsPending == true)
        {
            try { RecordFramePresentation(hdrSurface.RetryPresent()); }
            catch (Exception error) when (HdrViewerSurface.IsGraphicsError(error))
            {
                if (receivedHighDepthSdr) rgbPresenterFailed = true;
                ReleaseHdrPresenter();
                if (!locked && outbound is not null) Queue(Sill.Windows.Protocol.MessageKind.KeyframeRequest, [], true);
            }
        }
    }

    private void UseAutomaticScaling()
    {
        scalingUnavailable = true;
        ClearScaledPicture();
        scalingStatus.Text = "Using automatic scaling on this graphics device.";
        scalingStatus.Visibility = Visibility.Visible;
    }

    private void ClearScaledPicture()
    {
        scaledPicturePanel.Visibility = Visibility.Collapsed;
        try { scaler?.Dispose(); }
        catch (Exception error) when (HdrViewerSurface.IsGraphicsError(error)) { }
        finally { scaler = null; }
    }
}
