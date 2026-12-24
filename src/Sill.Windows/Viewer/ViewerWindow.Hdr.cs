using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sill.Windows.Protocol;
using System.Buffers;

namespace Sill.Windows.Viewer;

internal sealed partial class ViewerWindow
{
    private readonly SwapChainPanel hdrPanel = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed
    };
    private HdrViewerSurface? hdrSurface;
    private bool hdrDisplayEnabled, softwareToneMapping;
    private long retryHdrPresenterAt, nextHdrFrameRequest;
    private bool sessionHdrPreference;
    private bool rgbPresenterReady, rgbPresenterFailed, receivedHighDepthSdr;
    private ViewerHdrCapability hdrCapability;
    private long nextHdrDisplayCheck;
    private float hdrPeakNits = 1000;
    private float hdrHorizontalSpan = 1, hdrVerticalSpan = 1;
    private bool hdrLeadingCrop;
    private Func<nint, HdrDisplayInfo> hdrDisplayInfoReader = HdrViewerSurface.GetDisplayInfo;
    private nint WindowHandle => WinRT.Interop.WindowNative.GetWindowHandle(this);

    private bool PrepareHdrSurface()
    {
        hdrCapability = ViewerHdrCapability.Disabled;
        if (!sessionHdrPreference) { UpdateHdrStatus(); return false; }
        hdrCapability = ViewerHdrCapability.PresenterUnavailable;
        ReadHdrDisplayInfo();
        // Hello describes the current output. Later moves onto SDR use tone mapping.
        if (!hdrDisplayEnabled)
        {
            hdrCapability = ViewerHdrCapability.DisplaySdr;
            UpdateHdrStatus();
            return false;
        }
        hdrSurface ??= new(hdrPanel);
        hdrSurface.SyncToRefresh = mediaPreferences.VSync == 1;
        bool prepared = hdrSurface.Prepare(WindowHandle, requireHdr: false);
        if (prepared) hdrCapability = ViewerHdrCapability.CheckingDecoder;
        nextHdrDisplayCheck = Environment.TickCount64 + 1000;
        UpdateHdrStatus();
        return prepared;
    }

    private void BeginHdrSession()
    {
        softwareToneMapping = false;
        retryHdrPresenterAt = nextHdrFrameRequest = 0;
        rgbPresenterReady = rgbPresenterFailed = receivedHighDepthSdr = false;
        scalingUnavailable = false;
        scalingStatus.Visibility = Visibility.Collapsed;
        sessionHdrPreference = requestHdr.IsOn;
        hdrCapability = sessionHdrPreference ? ViewerHdrCapability.CheckingCapabilities : ViewerHdrCapability.Disabled;
        UpdateHdrStatus();
    }

    private void ConfigureHdrPreferences()
    {
        requestHdr.Toggled += (_, _) => UpdateHdrStatus();
        UpdateHdrStatus();
    }

    private void HdrNegotiated(bool enabled)
    {
        if (hdrCapability == ViewerHdrCapability.CheckingDecoder)
            hdrCapability = enabled ? ViewerHdrCapability.Requested : ViewerHdrCapability.DecoderUnavailable;
        UpdateHdrStatus();
    }

    private string HdrDiagnostics => softwareToneMapping ? "HDR HLG to SDR · software tone mapping" : receivedHighDepthSdr
        ? hdrPanel.Visibility == Visibility.Visible ? "10-bit SDR · scRGB" : "10-bit SDR · 8-bit output"
        : hdrPanel.Visibility == Visibility.Visible
        ? hdrDisplayEnabled ? "HDR HLG" : "HDR HLG to SDR"
        : "SDR";

    private void UpdateHdrStatus()
    {
        bool connected = session is not null;
        bool? receivedHdr = imageWidth > 0 && imageHeight > 0 ? !receivedHighDepthSdr && hdrPanel.Visibility == Visibility.Visible : null;
        string text = softwareToneMapping ? "Receiving HDR video. Showing SDR while the graphics presenter recovers." :
            ViewerHdrStatus.Describe(connected ? hdrCapability : ViewerHdrCapability.Disconnected,
            requestHdr.IsOn, receivedHdr, hdrDisplayEnabled);
        var features = connected ? currentCatalog?.EffectiveMacFeatures : null;
        requestHdr.IsEnabled = features?.CanOfferHlg != false;
        if (features is { CanOfferHlg: false, HandshakeHlg: true })
            text = "HDR was requested for this connection. Reconnect to use standard Sill video.";
        else if (features is { CanOfferHlg: false }) text = "This host is using standard Sill video.";
        else if (features is { ReconnectRequired: true } && requestHdr.IsOn)
            text = "Reconnect to request HDR with the new compatibility settings.";
        if (connected && requestHdr.IsOn != sessionHdrPreference)
            text += " The changed HDR preference applies on the next connection.";
        if (hdrStatus.Text != text) hdrStatus.Text = text;
    }

    private bool TryPresentHdr(ViewerVideoFrame frame)
    {
        if (Environment.TickCount64 < retryHdrPresenterAt) return false;
        if (Environment.TickCount64 >= nextHdrDisplayCheck)
        {
            ReadHdrDisplayInfo();
            nextHdrDisplayCheck = Environment.TickCount64 + 1000;
        }
        try
        {
            LayoutHdrPanel();
            if (hdrSurface is null)
            {
                hdrSurface = new(hdrPanel) { SyncToRefresh = mediaPreferences.VSync == 1 };
                if (!hdrSurface.Prepare(WindowHandle, requireHdr: false))
                {
                    ReleaseHdrPresenter();
                    return false;
                }
            }
            hdrSurface.DrawScaled = UsesCustomScaling ? DrawScaledHdr : null;
            RecordFramePresentation(hdrSurface.Present(frame, hdrDisplayEnabled, hdrHorizontalSpan, hdrVerticalSpan, hdrPeakNits, isSeamless));
            hdrPanel.Visibility = Visibility.Visible;
            return true;
        }
        catch (Exception error) when (HdrViewerSurface.IsGraphicsError(error))
        {
            ReleaseHdrPresenter();
            return false;
        }
    }

    private void ReleaseHdrPresenter()
    {
        hdrPanel.Visibility = Visibility.Collapsed;
        hdrSurface?.Dispose();
        hdrSurface = null;
        rgbPresenterReady = false;
        ClearScaledPicture();
        retryHdrPresenterAt = Environment.TickCount64 + 5000;
        nextHdrFrameRequest = retryHdrPresenterAt;
    }

    private async Task<bool> ShowPlanarBitmapAsync(ViewerVideoFrame frame, int width, int height, long generation)
    {
        if (session is not { } currentSession) return false;
        var token = currentSession.Token;
        int length = checked(width * height * 4);
        byte[] converted = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            await Task.Run(() =>
            {
                if (frame.Sdr10 is { } sdr) sdr.ConvertToBgra(frame.Data, converted, token);
                else HlgSdrBitmap.Convert(frame.Data, frame.Hlg!.Value, converted, token);
            }, token);
            if (windowClosed || locked || token.IsCancellationRequested || generation != presentationGeneration ||
                Volatile.Read(ref pictureResetPending) != 0 || Volatile.Read(ref latestCatalog) is { } next &&
                (next.Locked == true || currentCatalog is null || SourceChoice.Parse(next.Active) != SourceChoice.Parse(currentCatalog.Active))) return false;
            EnsureBitmap(width, height);
            using var pixels = new BitmapBuffer(decodedBitmap!.PixelBuffer, length);
            converted.AsSpan(0, length).CopyTo(pixels.Bytes);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        finally { ArrayPool<byte>.Shared.Return(converted); }
    }

    private bool TryPresentHighDepthSdr(ViewerVideoFrame frame)
    {
        if (Environment.TickCount64 < retryHdrPresenterAt) return false;
        try
        {
            hdrSurface ??= new(hdrPanel);
            hdrSurface.SyncToRefresh = mediaPreferences.VSync == 1;
            if (!rgbPresenterReady && !hdrSurface.Prepare(WindowHandle, requireHdr: false))
            {
                rgbPresenterFailed = true;
                ReleaseHdrPresenter();
                return false;
            }
            rgbPresenterReady = true;
            LayoutHdrPanel();
            hdrSurface.DrawScaled = UsesCustomScaling ? DrawScaledHdr : null;
            RecordFramePresentation(hdrSurface.Present(frame, hdrDisplayEnabled, hdrHorizontalSpan, hdrVerticalSpan, hdrPeakNits, isSeamless));
            hdrPanel.Visibility = Visibility.Visible;
            rgbPresenterFailed = false;
            return true;
        }
        catch (Exception error) when (HdrViewerSurface.IsGraphicsError(error))
        {
            rgbPresenterFailed = true;
            ReleaseHdrPresenter();
            return false;
        }
    }

    private void RefreshHdrDisplay()
    {
        if ((softwareToneMapping || (receivedHighDepthSdr && rgbPresenterFailed)) &&
            !presenting && !windowClosed && !locked && outbound is not null &&
            Environment.TickCount64 >= nextHdrFrameRequest)
        {
            // An idle host can stop sending frames. Request a fresh one to retry high-precision presentation.
            nextHdrFrameRequest = Environment.TickCount64 + 5000;
            Queue(MessageKind.KeyframeRequest, [], true);
        }
        if (windowClosed || session is null || !sessionHdrPreference || Environment.TickCount64 < nextHdrDisplayCheck) return;
        bool previousEnabled = hdrDisplayEnabled;
        float previousPeak = hdrPeakNits;
        ReadHdrDisplayInfo();
        nextHdrDisplayCheck = Environment.TickCount64 + 1000;
        if (previousEnabled == hdrDisplayEnabled && previousPeak == hdrPeakNits) return;
        RedrawHdrPicture();
        UpdateDiagnostics();
    }

    private void ReadHdrDisplayInfo()
    {
        var display = hdrDisplayInfoReader(WindowHandle);
        hdrDisplayEnabled = display.Enabled;
        hdrPeakNits = display.PeakNits;
    }

    private void RedrawHdrPicture()
    {
        if (hdrPanel.Visibility != Visibility.Visible || PictureResetIsPending || !presenting && Volatile.Read(ref latestFrame) is not null) return;
        try { RecordFramePresentation(hdrSurface?.Redraw(hdrDisplayEnabled, hdrHorizontalSpan, hdrVerticalSpan, hdrPeakNits, isSeamless) == true); }
        catch (Exception error) when (HdrViewerSurface.IsGraphicsError(error))
        {
            if (receivedHighDepthSdr) rgbPresenterFailed = true;
            ReleaseHdrPresenter();
            if (!locked && outbound is not null) Queue(MessageKind.KeyframeRequest, [], true);
        }
    }

    private void ClearHdrPicture()
    {
        hdrPanel.Visibility = Visibility.Collapsed;
        try { hdrSurface?.Clear(); }
        catch (Exception error) when (HdrViewerSurface.IsGraphicsError(error)) { ReleaseHdrPresenter(); }
    }

    private void LayoutHdrPanel()
    {
        if (imageWidth <= 0 || imageHeight <= 0) return;
        double viewportWidth = pictureScroll.ViewportWidth > 0 ? pictureScroll.ViewportWidth : stage.ActualWidth;
        double viewportHeight = pictureScroll.ViewportHeight > 0 ? pictureScroll.ViewportHeight : stage.ActualHeight;
        var layout = GetHdrLayout(EffectivePictureSize, imageWidth, imageHeight,
            viewportWidth, viewportHeight, stage.XamlRoot?.RasterizationScale ?? 1);
        // XAML rounds layout lengths. Ignore subpixel rounding when the requested size is unchanged.
        bool sizeChanged = !double.IsFinite(scaledPicturePanel.Width) || !double.IsFinite(scaledPicturePanel.Height) ||
            Math.Abs(scaledPicturePanel.Width - layout.Width) > .001 || Math.Abs(scaledPicturePanel.Height - layout.Height) > .001;
        if (sizeChanged)
        {
            hdrPanel.Width = scaledPicturePanel.Width = layout.Width;
            hdrPanel.Height = scaledPicturePanel.Height = layout.Height;
        }
        bool spanChanged = hdrHorizontalSpan != layout.HorizontalSpan || hdrVerticalSpan != layout.VerticalSpan || hdrLeadingCrop != isSeamless;
        hdrLeadingCrop = isSeamless;
        hdrHorizontalSpan = layout.HorizontalSpan;
        hdrVerticalSpan = layout.VerticalSpan;
        if (spanChanged || sizeChanged)
        {
            if (hdrPanel.Visibility == Visibility.Visible && !presenting) RedrawHdrPicture();
            else if (!presenting) DrawScaledSdr();
        }
    }

    internal static (double Width, double Height, float HorizontalSpan, float VerticalSpan) GetHdrLayout(
        ViewerPictureSize mode, int width, int height, double viewportWidth, double viewportHeight, double scale)
    {
        if (mode == ViewerPictureSize.ActualPixels) return (width / scale, height / scale, 1, 1);
        double horizontal = Math.Max(1, viewportWidth) / width;
        double vertical = Math.Max(1, viewportHeight) / height;
        if (mode == ViewerPictureSize.Fill)
        {
            double zoom = Math.Max(horizontal, vertical);
            return (Math.Max(1, viewportWidth), Math.Max(1, viewportHeight), (float)(horizontal / zoom), (float)(vertical / zoom));
        }
        double fit = Math.Min(horizontal, vertical);
        return (width * fit, height * fit, 1, 1);
    }
}
