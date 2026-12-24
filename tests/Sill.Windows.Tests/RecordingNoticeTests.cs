using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Sill.Windows.Host;
using Sill.Windows.Protocol;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class RecordingNoticeTests
{
    internal static async Task RunAsync()
    {
        Check(RecordingReport.CleanName("First\u202e\n device") == "First device", "reported labels exclude control and formatting characters");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        await using var host = new StreamHost("Test host", "unused", true, () => [], audioCapability: false);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var first = new TcpClient();
        using var second = new TcpClient();
        await first.ConnectAsync(IPAddress.Loopback, port, ct);
        using var server1 = await listener.AcceptTcpClientAsync(ct);
        await second.ConnectAsync(IPAddress.Loopback, port, ct);
        using var server2 = await listener.AcceptTcpClientAsync(ct);
        using var sessions = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var one = host.RunSessionAsync(server1.GetStream(), sessions.Token, pairedName: "Paired\u202e Name");
        var two = host.RunSessionAsync(server2.GetStream(), sessions.Token);
        try
        {
            await Wire.WriteAsync(first.GetStream(), MessageKind.Hello, Wire.Encode(new { protocol = 1 }), ct);
            await Wire.WriteAsync(second.GetStream(), MessageKind.Hello, Wire.Encode(new { protocol = 1 }), ct);
            await AssertCatalog(first.GetStream(), ct);
            await AssertCatalog(second.GetStream(), ct);
            await Send(first.GetStream(), "{\"fps\":30,\"frameAgeMs\":2,\"rttMs\":4,\"device\":\"First\\u202e\\n device\",\"recording\":true}");
            Check(host.State.RecordingDevices!.Single().Name == "Paired Name", "recording uses the sanitized paired label");
            Check(host.State.RecordingActivity!.Count == 1, "recording start enters local activity");
            await Send(first.GetStream(), "{\"fps\":30,\"frameAgeMs\":2,\"rttMs\":4,\"device\":\"First device\",\"recording\":true}");
            Check(host.State.RecordingActivity!.Count == 1, "duplicate report does not create another activity");
            await Send(second.GetStream(), "{\"fps\":30,\"frameAgeMs\":2,\"rttMs\":4,\"device\":\"Legacy\"}");
            Check(host.State.RecordingDevices!.Count == 1, "legacy statistics do not clear another peer");
            await Send(second.GetStream(), "{\"fps\":30,\"frameAgeMs\":2,\"rttMs\":4,\"device\":\"Second\",\"recording\":true}");
            Check(host.State.RecordingDevices!.Count == 2, "simultaneous recordings are retained separately");
            await Send(second.GetStream(), "{\"fps\":30,\"frameAgeMs\":2,\"rttMs\":4,\"device\":\"Second\",\"recording\":\"true\"}");
            await Send(second.GetStream(), "{\"fps\":30,\"frameAgeMs\":2,\"rttMs\":4,\"device\":\"Second\",\"recording\":true,\"recording\":false}");
            Check(host.State.RecordingDevices!.Count == 2, "malformed and duplicate fields leave the last report intact");
            host.SetSharingPaused(true);
            await Send(second.GetStream(), "{\"fps\":30,\"frameAgeMs\":2,\"rttMs\":4,\"device\":\"Second\",\"recording\":true}");
            Check(host.State.RecordingDevices!.Count == 2, "recording reports remain visible during privacy pause");
            await Send(first.GetStream(), "{\"fps\":30,\"frameAgeMs\":2,\"rttMs\":4,\"device\":\"First\"}");
            Check(host.State.RecordingDevices!.Single().Name == "Second", "omitting recording clears only that peer");
            second.Close();
            await Closed(two);
            Check(host.State.RecordingDevices!.Count == 0, "disconnection clears recording state");
            Check(host.State.RecordingActivity![0].Description.Contains("disconnected while recording"), "disconnection is visible in activity");
            using var reconnect = new TcpClient();
            await reconnect.ConnectAsync(IPAddress.Loopback, port, ct);
            using var server3 = await listener.AcceptTcpClientAsync(ct);
            var three = host.RunSessionAsync(server3.GetStream(), sessions.Token);
            await Wire.WriteAsync(reconnect.GetStream(), MessageKind.Hello, Wire.Encode(new { protocol = 1 }), ct);
            await AssertCatalog(reconnect.GetStream(), ct);
            Check(host.State.RecordingDevices!.Count == 0, "reconnecting does not inherit the previous recording state");
            reconnect.Close();
            await Closed(three);
        }
        finally
        {
            await sessions.CancelAsync();
            try { await Task.WhenAll(one, two); }
            catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException) { }
        }

        async Task Send(Stream stream, string json)
        {
            await Wire.WriteAsync(stream, MessageKind.ClientStats, System.Text.Encoding.UTF8.GetBytes(json), ct);
            byte[] nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(8);
            await Wire.WriteAsync(stream, MessageKind.Ping, nonce, ct);
            while (await Wire.ReadAsync(stream, Wire.MaxOtherHostPayload, ct) is { } message)
                if (message.Kind == MessageKind.Pong && message.Payload.SequenceEqual(nonce)) return;
            throw new EndOfStreamException();
        }

        async Task Closed(Task session)
        {
            try { await session.WaitAsync(ct); }
            catch (IOException) { }
        }
    }

    private static async Task AssertCatalog(Stream stream, CancellationToken ct)
    {
        while (await Wire.ReadAsync(stream, Wire.MaxOtherHostPayload, ct) is { } message)
            if (message.Kind == MessageKind.WindowList)
            {
                using var catalog = JsonDocument.Parse(message.Payload);
                Check(catalog.RootElement.GetProperty("recordings").GetInt32() == 1, "host advertises recording notices");
                return;
            }
        throw new EndOfStreamException();
    }
}
