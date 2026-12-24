namespace Sill.Windows.Viewer;

internal enum ViewerHdrCapability
{
    Disconnected, Disabled, CheckingCapabilities, DisplaySdr, PresenterUnavailable, CheckingDecoder, DecoderUnavailable, Requested, SdrFallback
}

internal static class ViewerHdrStatus
{
    internal static string Describe(ViewerHdrCapability capability, bool requestHdr, bool? receivedHdr, bool hdrDisplay)
    {
        if (receivedHdr == true)
            return hdrDisplay ? "Playing HDR video (HLG)."
                : "HDR video received and tone-mapped for the current SDR display.";
        string reason = capability switch
        {
            ViewerHdrCapability.Disabled => "HDR is off for this connection.",
            ViewerHdrCapability.SdrFallback => "HDR decoding failed. This connection uses SDR. Reconnect to try HDR again.",
            ViewerHdrCapability.CheckingCapabilities => "Checking HDR support for this connection.",
            ViewerHdrCapability.DisplaySdr when hdrDisplay => "This connection started without an HDR display. Reconnect to request HDR video.",
            ViewerHdrCapability.DisplaySdr => "To use HDR, turn on Use HDR for a display in Windows Settings, then reconnect.",
            ViewerHdrCapability.PresenterUnavailable => "Windows could not start HDR playback. Reconnect to try again.",
            ViewerHdrCapability.CheckingDecoder => "Checking HDR playback.",
            ViewerHdrCapability.DecoderUnavailable => "The selected FFmpeg could not decode 10-bit HDR video.",
            ViewerHdrCapability.Requested when receivedHdr == false => "The host selected SDR for this source.",
            ViewerHdrCapability.Requested => "HDR requested. Waiting for the host's video format.",
            _ when requestHdr => "Uses HDR when the host and this display support it.",
            _ => "New connections request SDR video."
        };
        return receivedHdr == false && capability != ViewerHdrCapability.Requested ? "Playing SDR. " + reason : reason;
    }
}
