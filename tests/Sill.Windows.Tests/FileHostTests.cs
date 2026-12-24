using System.Security.Cryptography;
using Sill.Windows.Files;
using Sill.Windows.Host;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Viewer;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class FileHostTests
{
    internal static async Task RunAsync()
    {
        var destination = Directory.CreateTempSubdirectory("sill-host-files-test-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct = timeout.Token;
            using var hostIdentity = HostIdentity.CreateEphemeral();
            using var deviceIdentity = HostIdentity.CreateEphemeral();
            using var otherIdentity = HostIdentity.CreateEphemeral();
            using var pairing = new PairingManager(hostIdentity, null, "Test host");
            int port = 0;
            await using var host = new StreamHost("Test host", "unused", true,
                () => hostIdentity.CreateSignedHostInfo("Test host", port), audioCapability: false, fileDestination: destination.FullName);
            Check(!host.ShareFiles, "file sharing defaults off");
            host.SetShareFiles(true);
            await using var listener = new LanServer(hostIdentity, pairing, (stream, peer, token) => host.RunSessionAsync(stream, token, peer.RemoteRoute));
            await listener.StartAsync(0, ct, loopbackOnly: true); port = listener.Port;
            try
            {
                await using var unknown = await NetworkingTests.ConnectAsync(hostIdentity, otherIdentity, port, LanServer.SessionProtocol, ct);
                Check(await NetworkingTests.ClosedAsync(unknown, ct), "unpaired peer cannot reach the file host");
            }
            catch (Exception error) when (error is IOException or System.Security.Authentication.AuthenticationException) { }
            var viewer = new ViewerClient(deviceIdentity, Path.Combine(destination.FullName, "hosts.dpapi"), "unused");
            await viewer.PairAsync("127.0.0.1", port, pairing.OpenPairingWindow(port).Code, ct);
            await using var network = await NetworkingTests.ConnectAsync(hostIdentity, deviceIdentity, port, LanServer.SessionProtocol, ct);
            {
                await Wire.WriteAsync(network, MessageKind.Hello, Wire.Encode(new { protocol = 1, files = 1 }), ct);
                while (await Wire.ReadAsync(network, Wire.MaxOtherHostPayload, ct) is { } msg)
                    if (msg.Kind == MessageKind.WindowList)
                    {
                        var root = Wire.Decode<System.Text.Json.JsonElement>(msg.Payload);
                        Check(root.GetProperty("files").GetInt32() == 1, "enabled host advertises incoming files");
                        break;
                    }
                byte[] bytes = "fixture"u8.ToArray();
                await Send(FileTransferCodec.Control(new("offer", Transfer: 40, Files: [new(7, "fixture.txt", (ulong)bytes.Length)])));
                Check((await ReadControl("answer")).Accept == true, "paired fixture's offer accepted");
                await Send(FileTransferCodec.Chunk(7, (ulong)bytes.Length, 0, bytes));
                Check((await ReadControl("ack")).Offset == (ulong)bytes.Length, "host acknowledges received bytes");
                string hash = Convert.ToBase64String(SHA256.HashData(bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                await Send(FileTransferCodec.Control(new("end", Transfer: 40, File: 7, Sha256: hash)));
                Check((await ReadControl("done")).Kept?.Length == 1, "host confirms a completed transfer");
                Check(File.ReadAllBytes(Path.Combine(destination.FullName, "fixture.txt")).SequenceEqual(bytes), "host saves verified bytes in fixture directory");
                await Send(FileTransferCodec.Control(new("offer", Transfer: 41, Files: [new(8, "blocked.txt", 2)])));
                Check((await ReadControl("answer")).Accept == true, "second offer accepted before pause");
                await Send(FileTransferCodec.Chunk(8, 2, 0, new byte[] { 1 }));
                await ReadControl("ack");
                host.SetSharingPaused(true);
                // Paused sessions do not expose file data; privacy is enforced independently of peer claims.
                await SendPing();
                Check(!File.Exists(Path.Combine(destination.FullName, "blocked.txt")) &&
                    !Directory.EnumerateFiles(destination.FullName, ".sill-*.part").Any(), "privacy pause removes an active partial");
                host.SetSharingPaused(false);
                host.SetShareFiles(false);
                await Send(FileTransferCodec.Control(new("offer", Transfer: 42, Files: [new(9, "disabled.txt", 0)])));
                await SendPing();
                Check(!File.Exists(Path.Combine(destination.FullName, "disabled.txt")), "disabled file sharing prevents a new file");
                var pickerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var pickerCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                host.PickFiles = async token =>
                {
                    pickerStarted.TrySetResult();
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                    catch (OperationCanceledException) { pickerCancelled.TrySetResult(); throw; }
                    return Array.Empty<string>();
                };
                host.SetShareFiles(true);
                await Send(FileTransferCodec.Control(new("pick", Transfer: 43)));
                await pickerStarted.Task.WaitAsync(ct);
                host.SetShareFiles(false);
                await pickerCancelled.Task.WaitAsync(ct);
                var pickCancel = await ReadControl("cancel", 43);
                Check(pickCancel.Transfer == 43 && pickCancel.Reason == "cancelled", "stopping sharing cancels an open remote picker");
                var closedStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var closedCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                host.PickFiles = async token =>
                {
                    closedStarted.TrySetResult();
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                    catch (OperationCanceledException) { closedCancelled.TrySetResult(); throw; }
                    return Array.Empty<string>();
                };
                host.SetShareFiles(true);
                var second = await NetworkingTests.ConnectAsync(hostIdentity, deviceIdentity, port, LanServer.SessionProtocol, ct);
                await Wire.WriteAsync(second, MessageKind.Hello, Wire.Encode(new { protocol = 1, files = 1 }), ct);
                while (await Wire.ReadAsync(second, Wire.MaxOtherHostPayload, ct) is { } initial)
                    if (initial.Kind == MessageKind.WindowList) break;
                var pick = FileTransferCodec.Control(new("pick", Transfer: 44));
                await Wire.WriteAsync(second, pick.Kind, pick.Payload, ct);
                await closedStarted.Task.WaitAsync(ct);
                await second.DisposeAsync();
                await closedCancelled.Task.WaitAsync(ct);

                async Task Send(WireMessage message) => await Wire.WriteAsync(network, message.Kind, message.Payload, ct);
                async Task<FileTransferControl> ReadControl(string op, uint? id = null)
                {
                    while (await Wire.ReadAsync(network, Wire.MaxOtherHostPayload, ct) is { } m)
                        if (m.Kind == MessageKind.FileTransfer && FileTransferCodec.DecodeControl(m.Payload) is { } c && c.Op == op && (id is null || c.Transfer == id)) return c;
                    throw new EndOfStreamException();
                }
                async Task SendPing()
                {
                    byte[] nonce = RandomNumberGenerator.GetBytes(8);
                    await Wire.WriteAsync(network, MessageKind.Ping, nonce, ct);
                    while (await Wire.ReadAsync(network, Wire.MaxOtherHostPayload, ct) is { } m)
                        if (m.Kind == MessageKind.Pong && m.Payload.SequenceEqual(nonce)) return;
                    throw new EndOfStreamException();
                }
            }
        }
        finally { destination.Delete(true); }
    }
}
