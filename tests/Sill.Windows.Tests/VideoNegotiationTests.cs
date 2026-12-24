using System.Threading.Channels;
using Sill.Windows.Host;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Viewer;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class VideoNegotiationTests
{
    internal static async Task RunAsync(string ffmpeg)
    {
        var directory = Directory.CreateTempSubdirectory("sill-video-negotiation-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var hostIdentity = HostIdentity.CreateEphemeral();
            using var viewerIdentity = HostIdentity.CreateEphemeral();
            using var pairing = new PairingManager(hostIdentity, null, "Video test host");
            int port = 0;
            await using var host = new StreamHost("Video test host", ffmpeg, true, () => hostIdentity.CreateSignedHostInfo("Video test host", port));
            await using var listener = new LanServer(hostIdentity, pairing, (stream, _, ct) => host.RunSessionAsync(stream, ct));
            await listener.StartAsync(0, timeout.Token, loopbackOnly: true);
            port = listener.Port; host.Start();
            var offer = pairing.OpenPairingWindow(port);
            var viewer = new ViewerClient(viewerIdentity, Path.Combine(directory.FullName, "pins.dpapi"), ffmpeg);
            await viewer.PairAsync("127.0.0.1", port, offer.Code, timeout.Token);
            var commands = Channel.CreateUnbounded<WireMessage>();
            var catalog = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var settings = new TaskCompletionSource<RemoteRunningStream>(TaskCreationOptions.RunContinuationsAsynchronously);
            var picture = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var session = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var viewing = viewer.ViewAsync("127.0.0.1", port, commands.Reader, _ => catalog.TrySetResult(), frame =>
            {
                using (frame) if (frame.Rgb16 is { Width: 640, Height: 360 } &&
                    frame.EncodedPicture is { Codec: "AV1", BitDepth: 10, Chroma444: true }) picture.TrySetResult();
            }, session.Token, callbacks: new(Settings: value =>
            {
                if (value.Stream is { Codec: "AV1 (experimental)", BitDepth: 10, Chroma: "4:4:4", Hdr: false } stream) settings.TrySetResult(stream);
            }), videoOptions: new(HardwareAcceleration: false, PreferredCodec: "av1", PreferredBitDepth: 10, PreferChroma444: true),
                highPrecisionSurfaceReady: true);
            try
            {
                await AwaitAsync(catalog.Task);
                Check(commands.Writer.TryWrite(ViewerCommands.SelectSource(new(SourceKind.Window, 1))), "select generated source on first connection");
                await AwaitAsync(Task.WhenAll(settings.Task, picture.Task));
                Check(settings.Task.Result.Encoder == "libaom-av1" && host.State.Stream is { Hdr: false, Encoder: "libaom-av1" }, "new host reports actual AV1 SDR encoder while viewer receives high depth frames");
                Console.WriteLine($"PASS first connection explicitly requests AV1 10-bit 444, receives RGBA16 and actual host status in {clock.Elapsed.TotalMilliseconds:F0} ms");
            }
            finally
            {
                await session.CancelAsync();
                try { await viewing; } catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException) { }
            }

            async Task AwaitAsync(Task expected)
            {
                if (await Task.WhenAny(expected, viewing).WaitAsync(timeout.Token) == viewing) { await viewing; throw new IOException("Video negotiation session ended before its expected result."); }
                await expected.WaitAsync(timeout.Token);
            }
        }
        finally { directory.Delete(true); }
    }
}
