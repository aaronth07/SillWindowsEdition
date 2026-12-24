using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Viewer;

namespace Sill.Windows.Tests;

internal static class RemoteAccessTests
{
    internal static async Task RunAsync()
    {
        var loopback = new IPEndPoint(IPAddress.Loopback, 1234);
        Check(!ViewerClient.IsRemoteRoute(loopback, loopback), "viewer loopback is local");
        Check(ViewerClient.IsRemoteRoute(null, loopback) && ViewerClient.IsRemoteRoute(loopback, null), "viewer unknown endpoint is remote");
        Check(!new RemoteAccessSettings().Allows(IPAddress.Parse("100.100.1.1")), "default denies VPN");
        var vpn = new RemoteAccessSettings(true, false, "example.test");
        Check(vpn.Allows(IPAddress.Parse("100.100.1.1")) && vpn.Allows(IPAddress.Parse("fd00::1")), "VPN ranges admitted with opt-in");
        Check(!vpn.Allows(IPAddress.Parse("203.0.113.1")), "VPN setting excludes internet");
        foreach (var invalid in new[] { "https://example.test", "example.test:7455", "a/b", "bad name", "fe80::1%4" })
        {
            try { (vpn with { Address = invalid }).Validate(); throw new InvalidOperationException("Accepted invalid address"); }
            catch (ArgumentException) { }
        }
        using var host = HostIdentity.CreateEphemeral();
        using var device = HostIdentity.CreateEphemeral();
        using var unknown = HostIdentity.CreateEphemeral();
        var enabled = new RemoteAccessSettings(true, true, "example.test", 8443, "internet");
        using (var envelope = JsonDocument.Parse(host.CreateSignedHostInfo("Test host", 7455, enabled)))
        {
            var json = Convert.FromBase64String(envelope.RootElement.GetProperty("info").GetString()!);
            var point = Convert.FromBase64String(envelope.RootElement.GetProperty("key").GetString()!);
            using var signingKey = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = point[1..33], Y = point[33..65] } });
            Check(signingKey.VerifyData(json, Convert.FromBase64String(envelope.RootElement.GetProperty("sig").GetString()!), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence), "signed address bytes verify");
            using var info = JsonDocument.Parse(json);
            Check(info.RootElement.GetProperty("v").GetInt32() == 1 && info.RootElement.GetProperty("remoteAccess").GetBoolean() && info.RootElement.GetProperty("addresses")[0].GetProperty("port").GetInt32() == 8443, "upstream MacInfo v1 address advertisement");
        }
        using var manager = new PairingManager(host, null, "Test host");
        var offer = manager.OpenPairingWindow();
        var codeKey = PairingCrypto.CodeKey(offer.Code.Replace(" ", ""), host.Fingerprint);
        Check(manager.HandleRequest(new PairRequest(1, "code", Base64Url.Encode(PairingCrypto.DeviceProof(codeKey, device.Fingerprint, host.Fingerprint)), "Test device"), device.Fingerprint, "local").Ok, "local fixture pairing");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        int sessions = 0;
        int routedSessions = 0;
        await using var server = new LanServer(host, manager, async (stream, peer, token) =>
        {
            Interlocked.Increment(ref sessions);
            if (peer.RemoteRoute) Interlocked.Increment(ref routedSessions);
            await Wire.WriteAsync(stream, MessageKind.Ping, Array.Empty<byte>(), token);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        server.IsLanRoute = (_, _) => false;
        await server.StartAsync(loopbackOnly: true, cancellationToken: deadline.Token);
        async Task Rejected(HostIdentity client, string protocol)
        {
            try
            {
                await using var tls = await NetworkingTests.ConnectAsync(host, client, server.Port, protocol, deadline.Token);
                Check(await NetworkingTests.ClosedAsync(tls, deadline.Token), "remote connection rejected");
            }
            catch (Exception error) when (error is IOException or AuthenticationException) { }
        }
        await Rejected(device, LanServer.SessionProtocol);
        server.SetRemoteAccess(enabled);
        await Rejected(unknown, LanServer.SessionProtocol);
        await Rejected(device, LanServer.PairingProtocol);
        Check(sessions == 0, "unpaired remote and remote pairing callbacks blocked");
        await using var first = await NetworkingTests.ConnectAsync(host, device, server.Port, LanServer.SessionProtocol, deadline.Token);
        Check((await Wire.ReadAsync(first, 4096, deadline.Token))?.Kind == MessageKind.Ping, "paired remote admitted over pinned mutual TLS");
        await using var second = await NetworkingTests.ConnectAsync(host, device, server.Port, LanServer.SessionProtocol, deadline.Token);
        Check((await Wire.ReadAsync(second, 4096, deadline.Token))?.Kind == MessageKind.Ping, "second remote session admitted");
        await Rejected(device, LanServer.SessionProtocol);
        server.SetRemoteAccess(enabled with { Enabled = false });
        Check(await NetworkingTests.ClosedAsync(first, deadline.Token) && await NetworkingTests.ClosedAsync(second, deadline.Token), "off cancels all remote sessions");
        Check(sessions == 2, "per-source remote session cap");
        Check(routedSessions == 2, "session handler receives remote route classification");
        await Rejected(device, LanServer.SessionProtocol);
        server.SetRemoteAccess(enabled);
        for (int attempt = 0; attempt < 5; attempt++) await Rejected(unknown, LanServer.SessionProtocol);
        await Rejected(device, LanServer.SessionProtocol);
        Check(sessions == 2, "repeated failed remote authentication blocks source");
        await server.StopAsync();
        string directory = Path.Combine(Path.GetTempPath(), "sill-remote-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new RemoteAccessPreferences(directory);
            store.Save(enabled);
            Check(new RemoteAccessPreferences(directory).Current == enabled, "DPAPI local preferences round trip");
            File.WriteAllText(Path.Combine(directory, "remote-access.dpapi"), "corrupted");
            Check(!new RemoteAccessPreferences(directory).Current.Enabled, "corrupt preferences fail closed");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }
    private static void Check(bool ok, string name) { if (!ok) throw new InvalidOperationException("Remote access: " + name); }
}

