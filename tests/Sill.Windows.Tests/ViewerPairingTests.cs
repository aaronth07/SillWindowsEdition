using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Viewer;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class ViewerPairingTests
{
    internal static async Task RunAsync()
    {
        var folder = Directory.CreateTempSubdirectory("sill-viewer-pairing-");
        try
        {
            await OpenSessionAsync(folder.FullName);
            await RejectedSessionAsync(folder.FullName, saved: false);
            await RejectedSessionAsync(folder.FullName, saved: true);
            Check(!ViewerClient.IsRemoteRoute(new IPEndPoint(IPAddress.Loopback, 1), new IPEndPoint(IPAddress.Loopback, 2)),
                "open viewer session accepts the local loopback route");
            Check(ViewerClient.IsRemoteRoute(new IPEndPoint(IPAddress.Parse("203.0.113.5"), 1), new IPEndPoint(IPAddress.Parse("192.0.2.1"), 2)),
                "open viewer session rejects an Internet route");
            Check(ViewerClient.IsRemoteRoute(null, null), "unknown viewer route requires a saved pairing");
        }
        finally { folder.Delete(true); }
        Console.WriteLine("PASS open local viewer TLS sessions, optional pairing, saved-key verification and transient metadata");
    }

    private static async Task OpenSessionAsync(string directory)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var host = HostIdentity.CreateEphemeral();
        using var viewer = HostIdentity.CreateEphemeral();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string path = Path.Combine(directory, "open.dpapi");
        var client = new ViewerClient(viewer, path, "unused");
        var catalog = new TaskCompletionSource<RemoteCatalog>(TaskCreationOptions.RunContinuationsAsynchronously);
        var outgoing = Channel.CreateUnbounded<WireMessage>();
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var switched = new TaskCompletionSource<RemoteCatalog>(TaskCreationOptions.RunContinuationsAsynchronously);
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int clipboardCalls = 0, offers = 0, settingsSeen = 0, sentInputs = 0, receivedInputs = 0;
        await using var files = new ViewerFileSession(directory, outgoing.Writer.WriteAsync,
            (_, _) => { Interlocked.Increment(ref offers); return Task.FromResult(false); }, _ => { }, deadline.Token);
        var server = Task.Run(async () =>
        {
            using var tcp = await listener.AcceptTcpClientAsync(deadline.Token);
            using var tls = new SslStream(tcp.GetStream());
            await tls.AuthenticateAsServerAsync(Options(host, certificate => HostIdentity.GetFingerprint(certificate) is { } fingerprint &&
                CryptographicOperations.FixedTimeEquals(fingerprint, viewer.Fingerprint)), deadline.Token);
            Check(tls.IsMutuallyAuthenticated && tls.SslProtocol == SslProtocols.Tls13 &&
                tls.NegotiatedApplicationProtocol.ToString() == LanServer.SessionProtocol, "open host retains mutual TLS 1.3 and Sill ALPN");
            var hello = await Wire.ReadAsync(tls, Wire.MaxClientPayload, deadline.Token);
            Check(hello?.Kind == MessageKind.Hello && !Wire.Decode<JsonElement>(hello.Payload).TryGetProperty("files", out _),
                "open viewer sends Hello without a file exchange offer");
            var raw = new RemoteCatalog("Fixture", [], null, null, Wire.Decode<JsonElement>("{\"none\":{}}"u8),
                SillMacFeatures: ["titlebarHitTest", "finderDrag"], Clipboard: 2, Files: 2, FilesDrag: 1);
            var claim = new RemoteHostSettings(new(60, 25000000, 1, false, false), false, false, false, SessionPaired: true);
            await Wire.WriteAsync(tls, MessageKind.HostSettings, Wire.Encode(claim), deadline.Token);
            await Wire.WriteAsync(tls, MessageKind.WindowList, Wire.Encode(raw), deadline.Token);
            await Wire.WriteAsync(tls, MessageKind.HostSettings, Wire.Encode(claim), deadline.Token);
            await Wire.WriteAsync(tls, MessageKind.Clipboard, ViewerCommands.Clipboard("host text").Payload, deadline.Token);
            await Wire.WriteAsync(tls, MessageKind.FileTransfer, Wire.Encode(new { op = "offer", transfer = 4,
                files = new[] { new { id = 1, name = "fixture.txt", size = 0 } } }), deadline.Token);
            await Wire.WriteAsync(tls, MessageKind.Pong, new byte[8], deadline.Token);
            while (await Wire.ReadAsync(tls, Wire.MaxClientPayload, deadline.Token) is { } command)
            {
                Check(command.Kind is not (MessageKind.FileTransfer or MessageKind.FileChunk), "open session cannot send files");
                if (command.Kind is MessageKind.Input or MessageKind.Pen)
                    Check(!written.Task.IsCompleted && ++receivedInputs <= 2, "no input to another login session");
                if (command.Kind == MessageKind.Ping && command.Payload.AsSpan().SequenceEqual("barrier"u8))
                    barrier.TrySetResult();
                if (command.Kind != MessageKind.Clipboard) continue;
                Check(Wire.Decode<RemoteClipboard>(command.Payload)?.Text == "explicit", "only the explicit text action reaches an open host");
                written.TrySetResult();
                await Wire.WriteAsync(tls, MessageKind.WindowList, Wire.Encode(raw with
                {
                    OffConsole = true, Windows = [new(1, "Window", "App")]
                }), deadline.Token);
            }
        }, deadline.Token);
        using var session = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var viewing = client.ViewAsync("127.0.0.1", port, outgoing.Reader, value =>
            {
                if (value.OffConsole == true) switched.TrySetResult(value);
                else catalog.TrySetResult(value);
            },
            frame => frame.Dispose(), session.Token, new(
                Clipboard: _ => Interlocked.Increment(ref clipboardCalls),
                SendingInput: () => Interlocked.Increment(ref sentInputs),
                Settings: state => { if (state.SessionPaired is false) Interlocked.Increment(ref settingsSeen); },
                PongPayload: _ => received.TrySetResult()), files: files);
        try
        {
            var ready = await catalog.Task.WaitAsync(deadline.Token);
            Check(ready.EffectiveMacFeatures is { TitlebarHitTest: true, SessionActive: true },
                "open session processes the authenticated host catalog and compatibility features");
            await received.Task.WaitAsync(deadline.Token);
            Check(ready is { OpenConnection: true, Files: null, FilesDrag: null } && !files.Allowed(1) &&
                settingsSeen == 2 && clipboardCalls == 0 && offers == 0, "peer pairing claims cannot enable local file or clipboard access");
            outgoing.Writer.TryWrite(ViewerCommands.Clipboard(accepts: 2));
            outgoing.Writer.TryWrite(ViewerCommands.Clipboard("automatic"));
            outgoing.Writer.TryWrite(new(MessageKind.FileTransfer, 0, false, Wire.Encode(new { op = "pick" })));
            outgoing.Writer.TryWrite(new(MessageKind.Input, 0, false, []));
            outgoing.Writer.TryWrite(new(MessageKind.Pen, 0, false, []));
            outgoing.Writer.TryWrite(ViewerCommands.Clipboard("explicit") with { ManualClipboard = true });
            await written.Task.WaitAsync(deadline.Token);
            Check(await switched.Task.WaitAsync(deadline.Token) is { Locked: true, Windows.Length: 0 },
                "a switched user is private even when locked is omitted");
            outgoing.Writer.TryWrite(new(MessageKind.Input, 0, false, []));
            outgoing.Writer.TryWrite(ViewerCommands.Clipboard("unavailable") with { ManualClipboard = true });
            outgoing.Writer.TryWrite(new(MessageKind.Ping, 0, false, "barrier"u8.ToArray()));
            await barrier.Task.WaitAsync(deadline.Token);
            Check(sentInputs == 2 && receivedInputs == sentInputs,
                "cursor acknowledgements count only the input and pen messages that reached the host");
            Check(!client.IsPaired("127.0.0.1", port) && client.KnownHosts.Length == 0 && !File.Exists(path),
                "open connection creates no saved pairing or host record");
            Check(!client.ClipboardEnabled("127.0.0.1", port) && !client.PenPressureEnabled("127.0.0.1", port),
                "open connection preserves optional input and clipboard defaults");
            Check(client.RawCatalogFor("127.0.0.1", port) is not null, "open session exposes only its live catalog");
        }
        finally
        {
            await session.CancelAsync();
            try { await viewing; } catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException) { }
            try { await server; } catch (Exception error) when (error is IOException or AuthenticationException) { }
        }
        Check(client.RawCatalogFor("127.0.0.1", port) is null && !client.CompatibilityFor("127.0.0.1", port, true).SessionActive,
            "closing an open session clears transient host metadata");
        Check(!new ViewerClient(viewer, path, "unused").IsPaired("127.0.0.1", port), "restarting preserves the absence of a pairing");
    }

    private static async Task RejectedSessionAsync(string directory, bool saved)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var host = HostIdentity.CreateEphemeral();
        using var previous = HostIdentity.CreateEphemeral();
        using var viewer = HostIdentity.CreateEphemeral();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string path = Path.Combine(directory, saved ? "saved.dpapi" : "required.dpapi");
        if (saved) SecretFile.Write(path, Wire.Encode(new[] { new SavedHost("127.0.0.1", port, previous.Fingerprint) }));
        var client = new ViewerClient(viewer, path, "unused");
        bool helloReceived = false;
        var server = Task.Run(async () =>
        {
            using var tcp = await listener.AcceptTcpClientAsync(deadline.Token);
            using var tls = new SslStream(tcp.GetStream());
            try
            {
                await tls.AuthenticateAsServerAsync(Options(host, _ => saved), deadline.Token);
                helloReceived = (await Wire.ReadAsync(tls, Wire.MaxClientPayload, deadline.Token))?.Kind == MessageKind.Hello;
            }
            catch (Exception error) when (error is AuthenticationException or IOException) { }
        }, deadline.Token);
        try
        {
            await client.ViewAsync("127.0.0.1", port, Channel.CreateUnbounded<WireMessage>().Reader,
                _ => throw new InvalidOperationException("Rejected host sent a catalog."), frame => frame.Dispose(), deadline.Token);
            throw new InvalidOperationException("Rejected host opened a session.");
        }
        catch (Exception error) when (error is AuthenticationException or IOException)
        {
            if (!saved) Check(error.Message.Contains("12-digit code", StringComparison.Ordinal), "pairing-required host reports the code option");
        }
        await server;
        Check(!helloReceived, "pairing refusal and a changed saved key send no Hello");
        Check(client.IsPaired("127.0.0.1", port) == saved && File.Exists(path) == saved,
            "rejected session leaves saved trust unchanged");
        if (saved)
        {
            var records = Wire.Decode<SavedHost[]>(SecretFile.Read(path));
            Check(records is { Length: 1 } && records[0].Fingerprint.AsSpan().SequenceEqual(previous.Fingerprint),
                "changed saved certificate cannot replace the existing fingerprint");
        }
    }

    private static SslServerAuthenticationOptions Options(HostIdentity identity, Func<System.Security.Cryptography.X509Certificates.X509Certificate?, bool> validate)
        => new()
        {
            ServerCertificate = identity.Certificate,
            ClientCertificateRequired = true,
            EnabledSslProtocols = SslProtocols.Tls13,
            AllowTlsResume = false,
            AllowRenegotiation = false,
            ApplicationProtocols = [new(LanServer.SessionProtocol)],
            RemoteCertificateValidationCallback = (_, certificate, _, _) => validate(certificate)
        };
}
