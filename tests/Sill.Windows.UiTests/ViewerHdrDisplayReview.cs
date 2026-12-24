using System.Buffers;
using System.Threading.Channels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Viewer;

namespace Sill.Windows.UiTests;

public sealed partial class TestApplication
{
    private static async Task CheckHdrDisplayMoveAsync(string state)
    {
        using var identity = HostIdentity.CreateEphemeral();
        using var lifetime = new CancellationTokenSource();
        var viewer = new ViewerWindow(new ViewerClient(identity, Path.Combine(state, "hosts.dpapi"), ""), false, state);
        var outbound = Channel.CreateUnbounded<WireMessage>();
        SetPrivateField(viewer, "session", lifetime);
        SetPrivateField(viewer, "outbound", outbound);
        var observed = new HdrDisplayInfo(false, 1000);
        SetPrivateField(viewer, "hdrDisplayInfoReader", new Func<nint, HdrDisplayInfo>(_ => observed));
        var request = GetPrivateField<ToggleSwitch>(viewer, "requestHdr");
        try
        {
            request.IsOn = true;
            InvokePrivate(viewer, "BeginHdrSession");
            InvokePrivate(viewer, "PrepareHdrSurface");
            Require(GetPrivateField<ViewerHdrCapability>(viewer, "hdrCapability") == ViewerHdrCapability.DisplaySdr,
                "SDR-only installations must keep the ordinary SDR connection");
            observed = new(true, 600);
            Refresh();
            Require(GetPrivateField<TextBlock>(viewer, "hdrStatus").Text.Contains("Reconnect", StringComparison.Ordinal),
                "enabling HDR after an SDR-only handshake must explain the required reconnect");

            InvokePrivate(viewer, "BeginHdrSession");
            InvokePrivate(viewer, "PrepareHdrSurface");
            Require(GetPrivateField<ViewerHdrCapability>(viewer, "hdrCapability") == ViewerHdrCapability.CheckingDecoder,
                "a reconnect on the active HDR display must check the decoder");
            InvokePrivate(viewer, "HdrNegotiated", true);
            observed = new(false, 1000);
            Refresh();
            var source = new RemoteWindow(17, "Synthetic HDR window", "Editor", "org.example.editor", 128, 72);
            ApplyCatalog(viewer, Catalog(new(SourceKind.Window, source.Id), [source]));
            await RenderAsync((FrameworkElement)viewer.Content, 820, 550, Path.Combine(state, "hdr-display-fixture.png"));
            // Commit the initial layout before measuring the effects of moving the viewer.
            InvokePrivate(viewer, "SendPendingViewport");
            foreach (var initial in DrainCommands(outbound))
                Require(initial.Kind == MessageKind.Viewport,
                    $"Unexpected {initial.Kind} while preparing the HDR display fixture.");
            FeedHlg();
            await UntilAsync(() => !GetPrivateField<bool>(viewer, "presenting"), "SDR tone-mapped HLG frame");
            var panel = GetPrivateField<SwapChainPanel>(viewer, "hdrPanel");
            Require(panel.Visibility == Visibility.Visible && GetPrivateField<TextBlock>(viewer, "hdrStatus").Text.Contains("tone-mapped", StringComparison.Ordinal),
                "HLG must use the scRGB tone-mapping path after moving to SDR");
            var presenter = GetPrivateField<HdrViewerSurface>(viewer, "hdrSurface");
            observed = new(true, 600);
            Refresh();
            Require(GetPrivateField<TextBlock>(viewer, "hdrStatus").Text.Contains("Playing HDR", StringComparison.Ordinal),
                "moving to an HDR display must update actual output within the connection");
            FeedHlg();
            Require(ReferenceEquals(presenter, GetPrivateField<HdrViewerSurface>(viewer, "hdrSurface")) &&
                ReferenceEquals(lifetime, GetPrivateField<CancellationTokenSource>(viewer, "session")) && !lifetime.IsCancellationRequested,
                "display transitions must preserve the presenter and session");
            observed = new(false, 1000);
            Refresh();
            Require(GetPrivateField<TextBlock>(viewer, "hdrStatus").Text.Contains("tone-mapped", StringComparison.Ordinal),
                "moving back to SDR must restore tone mapping");
            if (outbound.Reader.TryRead(out var unexpected))
                throw new InvalidOperationException($"Unexpected {unexpected.Kind} during a display transition.");

            await CheckHdrPresenterRecoveryAsync(viewer);

            request.IsOn = false;
            InvokePrivate(viewer, "BeginHdrSession");
            InvokePrivate(viewer, "PrepareHdrSurface");
            Require(GetPrivateField<ViewerHdrCapability>(viewer, "hdrCapability") == ViewerHdrCapability.Disabled,
                "explicit HDR off must suppress HDR negotiation even with active HDR displays");
            Require(!viewer.AppWindow.IsVisible, "the fixture must keep the viewer hidden");
            Console.WriteLine("PASS hidden viewer SDR-to-HDR-to-SDR display observation, cold capability checks, explicit HDR off and same-session presentation.");
        }
        finally
        {
            SetPrivateField(viewer, "session", null);
            SetPrivateField(viewer, "outbound", null);
            viewer.Close();
        }

        void Refresh()
        {
            SetPrivateField(viewer, "nextHdrDisplayCheck", 0L);
            InvokePrivate(viewer, "RefreshHdrDisplay");
        }
        void FeedHlg()
        {
            const int width = 128, height = 72;
            byte[] pixels = ArrayPool<byte>.Shared.Rent(width * height * 3);
            var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(pixels.AsSpan(0, width * height * 3));
            samples[..(width * height)].Fill(721 << 6);
            samples[(width * height)..].Fill(512 << 6);
            SetPrivateField(viewer, "latestFrame", new ViewerVideoFrame(pixels, hlg: new(width, height, 0)));
            InvokePrivate(viewer, "PresentLatestFrame");
        }
        static void Require(bool condition, string reason)
        {
            if (!condition) throw new InvalidOperationException(reason);
        }
    }
}
