using System.Net;
using System.Text;
using System.Text.Json;
using Sill.Windows.Host;
using Sill.Windows.Desktop;
using Sill.Windows.Files;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class OpenHostTests
{
    internal static async Task RunAsync()
    {
        var directory = Directory.CreateTempSubdirectory("sill-open-host-test-");
        try
        {
            var preferences = new PairingRequirementPreferences(directory.FullName);
            Check(preferences.Required, "pairing defaults on");
            preferences.Save(false);
            Check(!new PairingRequirementPreferences(directory.FullName).Required, "explicit opt-out persists");
            File.WriteAllBytes(Path.Combine(directory.FullName, "pairing-requirement.dpapi"), [1, 2, 3]);
            Check(new PairingRequirementPreferences(directory.FullName).Required, "damaged security preference fails closed");
            var packet = MdnsAdvertiser.BuildResponse("Host._sill._tcp.local.", "host.local.", 7455,
                Base64Url.Encode(new byte[12]), [IPAddress.Loopback], requirePairing: false);
            Check(Encoding.UTF8.GetString(packet).Contains("p=0"), "discovery identifies open local admission");
            await AdmissionAsync(directory.FullName);
        }
        finally { directory.Delete(true); }
        Console.WriteLine("PASS open LAN admission, host restrictions, revocation and secure defaults");
    }

    private static async Task AdmissionAsync(string directory)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        using var hostIdentity = HostIdentity.CreateEphemeral();
        using var device = HostIdentity.CreateEphemeral();
        using var pairing = new PairingManager(hostIdentity, null, "Fixture");
        int port = 0;
        var clipboard = new ClipboardFixture();
        await using var host = new StreamHost("Fixture", "unused", true,
            () => hostIdentity.CreateSignedHostInfo("Fixture", port), audioCapability: false, clipboardFixture: clipboard, fileDestination: directory);
        host.SetShareFiles(true);
        int picks = 0;
        host.PickFiles = _ =>
        {
            Interlocked.Increment(ref picks);
            return Task.FromResult<IReadOnlyList<string>>([]);
        };
        host.SetClipboard(true, 0);
        await using var server = new LanServer(hostIdentity, pairing,
            (stream, peer, token) => host.RunSessionAsync(stream, token, peer.RemoteRoute, peer.Name, peer.Paired));
        await server.StartAsync(0, ct, loopbackOnly: true); port = server.Port;
        await using (var denied = await NetworkingTests.ConnectAsync(hostIdentity, device, port, LanServer.SessionProtocol, ct))
            Check(await NetworkingTests.ClosedAsync(denied, ct), "unknown session is refused by default");
        server.SetRequirePairing(false);
        await using (var open = await NetworkingTests.ConnectAsync(hostIdentity, device, port, LanServer.SessionProtocol, ct))
        {
            await Wire.WriteAsync(open, MessageKind.Hello, Wire.Encode(new { protocol = 1, files = 1 }), ct);
            bool catalogSeen = false, settingsSeen = false;
            while (!catalogSeen || !settingsSeen)
            {
                var message = await Wire.ReadAsync(open, Wire.MaxOtherHostPayload, ct) ?? throw new EndOfStreamException();
                var value = Wire.Decode<JsonElement>(message.Payload);
                if (message.Kind == MessageKind.WindowList)
                {
                    Check(!value.TryGetProperty("files", out var files) || files.ValueKind == JsonValueKind.Null, "unpaired catalog does not advertise files");
                    Check(!value.TryGetProperty("clipboard", out var clipboardCapability) || clipboardCapability.ValueKind == JsonValueKind.Null, "unpaired catalog does not advertise clipboard");
                    catalogSeen = true;
                }
                if (message.Kind == MessageKind.HostSettings)
                {
                    Check(!value.GetProperty("sessionPaired").GetBoolean(), "unpaired session is identified to viewer");
                    settingsSeen = true;
                }
            }
            await Wire.WriteAsync(open, MessageKind.ChangeSettings, Wire.Encode(new { token = 17, bitrate = 150000000 }), ct);
            while (true)
            {
                var message = await Wire.ReadAsync(open, Wire.MaxOtherHostPayload, ct) ?? throw new EndOfStreamException();
                if (message.Kind != MessageKind.HostSettings) continue;
                var value = Wire.Decode<JsonElement>(message.Payload);
                if (value.TryGetProperty("answering", out var answer) && answer.ValueKind == JsonValueKind.Number && answer.GetInt32() == 17) break;
            }
            Check(host.State.Settings.Bitrate != 150_000_000, "unpaired client cannot change host settings");
            await Wire.WriteAsync(open, MessageKind.Clipboard, Wire.Encode(new ClipboardMessage("fixture")), ct);
            var offer = FileTransferCodec.Control(new("offer", Transfer: 4, Files: [new(1, "blocked.txt", 0)]));
            await Wire.WriteAsync(open, offer.Kind, offer.Payload, ct);
            var pick = FileTransferCodec.Control(new("pick", Transfer: 5));
            await Wire.WriteAsync(open, pick.Kind, pick.Payload, ct);
            byte[] nonce = [1, 2, 3, 4, 5, 6, 7, 8];
            await Wire.WriteAsync(open, MessageKind.Ping, nonce, ct);
            while (true)
            {
                var message = await Wire.ReadAsync(open, Wire.MaxOtherHostPayload, ct) ?? throw new EndOfStreamException();
                if (message.Kind == MessageKind.Pong && message.Payload.SequenceEqual(nonce)) break;
            }
            Check(clipboard.Writes == 0 && !File.Exists(Path.Combine(directory, "blocked.txt")),
                "unpaired clipboard and file requests are rejected even when sharing is enabled");
            Check(Volatile.Read(ref picks) == 0, "unpaired requests never invoke the file picker");
            Check(pairing.PairedDevices.Count == 0, "open session does not save a device");
            server.SetRequirePairing(true);
            Check(await NetworkingTests.ClosedAsync(open, ct), "enabling pairing revokes active unpaired sessions");
        }
        server.SetRequirePairing(false);
        server.SetRemoteAccess(new RemoteAccessSettings(true, true, "example.test", Kind: "internet"));
        server.IsLanRoute = (_, _) => false;
        await using (var away = await NetworkingTests.ConnectAsync(hostIdentity, device, port, LanServer.SessionProtocol, ct))
            Check(await NetworkingTests.ClosedAsync(away, ct), "unpaired session is refused on remote routes");
    }

    private sealed class ClipboardFixture : IClipboardAccess
    {
        internal int Writes;
        public uint SequenceNumber => 0;
        public bool TryRead(out string? text) { text = null; return false; }
        public bool TryWrite(string text) { Writes++; return true; }
    }
}
