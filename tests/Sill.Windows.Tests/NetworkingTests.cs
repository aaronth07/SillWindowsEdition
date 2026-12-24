using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;

namespace Sill.Windows.Tests;

public static class NetworkingTests
{
    public static async Task<bool> RunDiscoveryAsync()
    {
        var address = NetworkInterface.GetAllNetworkInterfaces()
            .Where(a => a.OperationalStatus == OperationalStatus.Up && a.SupportsMulticast && a.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
            .SelectMany(a => a.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
        if (address is null)
        {
            Console.WriteLine("SKIP: multicast discovery requires an active LAN interface with IPv4.");
            return false;
        }
        const string service = "_silltest._tcp.local.";
        await using var advertiser = new MdnsAdvertiser("Test host", 7455, Base64Url.Encode(new byte[12]), service);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await advertiser.StartAsync(timeout.Token);
        using var querySocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        querySocket.Bind(new IPEndPoint(address, 0));
        querySocket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
        querySocket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
        var query = Query(service); query[0] = 0x12; query[1] = 0x34; query[^2] = 0x80;
        await querySocket.SendToAsync(query, SocketFlags.None, new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353), timeout.Token);
        var response = new byte[9000];
        var length = await querySocket.ReceiveAsync(response, SocketFlags.None, timeout.Token);
        Check(length > 12 && response[0] == 0x12 && response[1] == 0x34 && (response[2] & 0x80) != 0, "live multicast discovery response");
        Check(BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(4)) == 1, "legacy unicast response echoes question");
        Check(Encoding.UTF8.GetString(response, 0, length).Contains("p=1"), "live discovery advertises pairing");
        var nearby = await NearbyHosts.FindAsync(timeout.Token, service);
        Check(nearby.Any(host => host.Name.StartsWith("Test host (", StringComparison.Ordinal) && host.Port == 7455 &&
            host.Address == address.ToString()), "the viewer discovers the advertised name, address and port");
        using var receiver = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        receiver.ExclusiveAddressUse = false;
        receiver.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        receiver.Bind(new IPEndPoint(IPAddress.Any, 5353));
        receiver.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(IPAddress.Parse("224.0.0.251"), address));
        await advertiser.DisposeAsync();
        do { length = await receiver.ReceiveAsync(response, SocketFlags.None, timeout.Token); }
        while (length < 12 || (response[2] & 0x80) == 0 || !Encoding.UTF8.GetString(response, 0, length).Contains("silltest"));
        Check(AllTtlsZero(response.AsSpan(0, length)), "live mDNS goodbye has zero TTL");
        return true;
    }

    public static async Task RunAsync()
    {
        CryptographicVectors();
        PairingRules();
        Persistence();
        DiscoveryPackets();
        await TlsAdmissionAsync();
        await RemoteAccessTests.RunAsync();
        await ViewerPairingTests.RunAsync();
    }

    private static void CryptographicVectors()
    {
        var host = Convert.FromHexString("348a629f5ceed032c3e8706ec47d9bfafb00fb4250b018dd965435ca50cb836e");
        var device = Convert.FromHexString("263a4dbe41488fb87214b0032339dbb9f0c8da14c16dfcf13084bf3c2552eca5");
        var key = PairingCrypto.CodeKey("482913557208", host);
        Check(Convert.ToHexString(key).Equals("e9baf879a1cc4ac8b21554df480b6c1621671319107c91e7cb05d154f649d31d", StringComparison.OrdinalIgnoreCase), "upstream PBKDF2 vector");
        Check(Base64Url.Encode(PairingCrypto.DeviceProof(key, device, host)) == "dk7PZj4vHsAxj--1u9Vg7ehSn8a1tWc0RCG46YpFVO8", "upstream device code proof");
        Check(Base64Url.Encode(PairingCrypto.HostProof(key, host, device)) == "6BmGWC9XT8J8OY8phhq9bASgoSnoWpRxBeqZtvRrWmk", "upstream host code proof");
        byte[] secret = Enumerable.Repeat((byte)0x22, 16).ToArray();
        Check(Base64Url.Encode(PairingCrypto.DeviceProof(secret, device, host)) == "AyZAJqNTU5nSKEaHx6RZOf0K5dOeygR_8JSrCV_gNOo", "upstream QR device proof");
        Check(Base64Url.Encode(PairingCrypto.HostProof(secret, host, device)) == "XAX-uZPsq_Ax8fvI_sV7Ex0a-ROi19rI-FW-ykPh9TE", "upstream QR host proof");
        Check(PairingCrypto.IsValidCode("482913557208"), "upstream Damm code");
        for (int iteration = 0; iteration < 20; iteration++)
        {
            var code = PairingCrypto.GenerateCode();
            Check(PairingCrypto.IsValidCode(code), "generated code checksum");
            for (int i = 0; i < code.Length; i++)
                for (int digit = 0; digit < 10; digit++)
                    if (code[i] != '0' + digit)
                        Check(!PairingCrypto.IsValidCode(code[..i] + (char)('0' + digit) + code[(i + 1)..]), "single digit substitution");
        }
        Check(Base64Url.Decode("AA==") is null && Base64Url.Decode("AB") is null && Base64Url.Decode("AA+") is null, "canonical base64url");
        Check(HostIdentity.MakeHostId(new byte[32]) == "0000000000000000", "Crockford identifier");
        Check(LanAddressPolicy.ContainsPrefix(IPAddress.Parse("192.0.2.1"), 24, IPAddress.Parse("192.0.2.200")), "on-link prefix");
        Check(!LanAddressPolicy.ContainsPrefix(IPAddress.Parse("192.0.2.1"), 24, IPAddress.Parse("192.0.3.1")), "off-link prefix");
        Check(!LanAddressPolicy.IsPrivateOrLinkLocal(IPAddress.Parse("100.64.0.1")) && !LanAddressPolicy.IsPrivateOrLinkLocal(IPAddress.Parse("203.0.113.1")), "routed sources");
        Check(LanServer.SourceGroup(IPAddress.Parse("2001:db8:1234:5678:abcd::1")) == LanServer.SourceGroup(IPAddress.Parse("2001:db8:1234:5678:abcd::2")), "IPv6 admission group");
        Check(LanAddressPolicy.MatchesScope(IPAddress.Parse("fe80::2"), IPAddress.Parse("fe80::1%7"), 7), "missing remote IPv6 scope uses arrival interface");
        Check(!LanAddressPolicy.MatchesScope(IPAddress.Parse("fe80::2%8"), IPAddress.Parse("fe80::1%7"), 7), "mismatched remote IPv6 scope rejected");
        Check(!LanAddressPolicy.MatchesScope(IPAddress.Parse("fe80::2%7"), IPAddress.Parse("fe80::1%8"), 7), "mismatched local IPv6 scope rejected");
    }

    private static void PairingRules()
    {
        using var host = HostIdentity.CreateEphemeral();
        using var device = HostIdentity.CreateEphemeral();
        using var manager = new PairingManager(host, null, "Test host");
        var ask = new PairRequest(1, "ask", "", "Test device", Cable: true);
        Check(manager.HandleRequest(ask, device.Fingerprint, "192.0.2.1").Reason == "openOnMac", "host consent required");
        manager.IsHostLocked = () => true;
        Check(manager.HandleRequest(ask, device.Fingerprint, "192.0.2.1").Reason == "locked", "locked host pairing");
        manager.IsHostLocked = () => false;
        var offer = manager.OpenPairingWindow();
        Check(manager.HandleRequest(ask, device.Fingerprint, "192.0.2.1").Reason == "shown", "open window ask");
        Check(manager.HandleRequest(new(2, "code", "", "Test device"), device.Fingerprint, "192.0.2.1").Reason == "closed", "unknown pairing generation");
        var key = PairingCrypto.CodeKey(offer.Code.Replace(" ", ""), host.Fingerprint);
        var proof = Base64Url.Encode(PairingCrypto.DeviceProof(key, device.Fingerprint, host.Fingerprint));
        var request = new PairRequest(1, "code", proof, "Test\n device\u202e");
        var result = manager.HandleRequest(request, device.Fingerprint, "192.0.2.1");
        Check(result.Ok && result.MacID == host.HostId && result.RecognitionKey == host.RecognitionKey, "pairing accepted");
        Check(result.Proof == Base64Url.Encode(PairingCrypto.HostProof(key, host.Fingerprint, device.Fingerprint)), "reciprocal proof");
        Check(manager.IsPaired(device.Fingerprint) && manager.PairedDevices.Single().Name == "Test device", "pinned device record");
        Check(manager.HandleRequest(request, device.Fingerprint, "192.0.2.1").Reason == "closed", "single-use pairing window");
        manager.RemovePairedDevice(Base64Url.Encode(device.Fingerprint));
        Check(!manager.IsPaired(device.Fingerprint), "revocation");
        manager.OpenPairingWindow();
        var wrong = manager.HandleRequest(request, device.Fingerprint, "192.0.2.1");
        Check(wrong.Reason == "code" && wrong.TriesLeft == 4, "wrong proof counted");
        Check(manager.HandleRequest(request, device.Fingerprint, "192.0.2.1").Reason == "busy", "proof spacing");
        manager.CancelPairingWindow();
        Check(manager.CurrentOffer is null && manager.HandleRequest(request, device.Fingerprint, "192.0.2.1").Reason == "closed", "host cancels pairing");
        var clock = new ManualTimeProvider();
        using var timed = new PairingManager(host, null, "Test host", clock);
        var timedOffer = timed.OpenPairingWindow();
        var timedKey = PairingCrypto.CodeKey(timedOffer.Code.Replace(" ", ""), host.Fingerprint);
        var timedRequest = new PairRequest(1, "code", Base64Url.Encode(PairingCrypto.DeviceProof(timedKey, device.Fingerprint, host.Fingerprint)), "Test device");
        clock.Advance(TimeSpan.FromMinutes(5));
        Check(timed.HandleRequest(timedRequest, device.Fingerprint, "192.0.2.1").Reason == "expired" && !timed.IsPaired(device.Fingerprint), "pairing expires on monotonic time");
        timed.OpenPairingWindow();
        for (int attempt = 0; attempt < 5; attempt++)
        {
            var rejection = timed.HandleRequest(new(1, "code", "", "Test device"), device.Fingerprint, "192.0.2.1");
            Check(rejection.Reason == (attempt == 4 ? "stopped" : "code"), "fifth wrong proof stops pairing");
            clock.Advance(TimeSpan.FromSeconds(10));
        }
        Check(timed.CurrentOffer is null, "failed window closed");
        var qrOffer = timed.OpenPairingWindow();
        var secretField = new Uri(qrOffer.Link).Query.TrimStart('?').Split('&').Single(field => field.StartsWith("s=", StringComparison.Ordinal));
        var qrKey = Base64Url.Decode(secretField[2..])!;
        var qrProof = Base64Url.Encode(PairingCrypto.DeviceProof(qrKey, device.Fingerprint, host.Fingerprint));
        using var impostor = HostIdentity.CreateEphemeral();
        Check(timed.HandleRequest(new(1, "qr", qrProof, "Test device"), impostor.Fingerprint, "192.0.2.1").Reason == "code", "proof binds TLS device key");
        clock.Advance(TimeSpan.FromSeconds(5));
        Check(timed.HandleRequest(new(1, "qr", qrProof, "Test device"), device.Fingerprint, "192.0.2.1").Ok, "QR pairing path");
        var signed = JsonDocument.Parse(host.CreateSignedHostInfo("Test host", 7455));
        var info = Convert.FromBase64String(signed.RootElement.GetProperty("info").GetString()!);
        var point = Convert.FromBase64String(signed.RootElement.GetProperty("key").GetString()!);
        using var verifier = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = point[1..33], Y = point[33..65] } });
        Check(verifier.VerifyData(info, Convert.FromBase64String(signed.RootElement.GetProperty("sig").GetString()!), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence), "signed host info");
    }

    private static void Persistence()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The Windows networking suite requires DPAPI.");
        var directory = Path.Combine(Path.GetTempPath(), "sill-network-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var first = HostIdentity.LoadOrCreate(directory);
            using var second = HostIdentity.LoadOrCreate(directory);
            Check(first.Fingerprint.SequenceEqual(second.Fingerprint) && first.RecognitionKey == second.RecognitionKey, "DPAPI identity reload");
            using var client = HostIdentity.CreateEphemeral();
            using (var manager = new PairingManager(first, directory, "Test host"))
            {
                var offer = manager.OpenPairingWindow();
                var key = PairingCrypto.CodeKey(offer.Code.Replace(" ", ""), first.Fingerprint);
                var result = manager.HandleRequest(new(1, "code", Base64Url.Encode(PairingCrypto.DeviceProof(key, client.Fingerprint, first.Fingerprint)), "Test device"), client.Fingerprint, "192.0.2.1");
                Check(result.Ok, "persistent pairing");
            }
            using (var manager = new PairingManager(second, directory, "Test host"))
            { Check(manager.IsPaired(client.Fingerprint), "persistent pin reload"); manager.RemovePairedDevice(Base64Url.Encode(client.Fingerprint)); }
            using (var manager = new PairingManager(second, directory, "Test host")) Check(!manager.IsPaired(client.Fingerprint), "persistent revocation");
            var path = Path.Combine(directory, "identity.dpapi");
            var bytes = File.ReadAllBytes(path); bytes[^1] ^= 1; File.WriteAllBytes(path, bytes);
            bool rejected = false;
            try { using var damaged = HostIdentity.LoadOrCreate(directory); }
            catch (Exception error) when (error is Win32Exception or CryptographicException) { rejected = true; }
            Check(rejected, "damaged identity fails closed");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    private static void DiscoveryPackets()
    {
        const string instance = "Test host._sill._tcp.local.", target = "sill-test.local.";
        var query = Query(MdnsAdvertiser.ServiceType);
        Check(MdnsAdvertiser.IsRelevantQuery(query, instance, target, out bool unicast) && !unicast, "service query");
        query[^2] = 0x80;
        Check(MdnsAdvertiser.IsRelevantQuery(query, instance, target, out unicast) && unicast, "unicast query bit");
        query[2] = 0x80;
        Check(!MdnsAdvertiser.IsRelevantQuery(query, instance, target, out _), "ignore responses");
        query = Query("_other._tcp.local.");
        Check(!MdnsAdvertiser.IsRelevantQuery(query, instance, target, out _), "other service");
        query = new byte[18]; query[5] = 1; query[12] = 0xc0; query[13] = 12;
        Check(!MdnsAdvertiser.IsRelevantQuery(query, instance, target, out _), "compression loop");
        var response = MdnsAdvertiser.BuildResponse(instance, target, 7455, Base64Url.Encode(new byte[12]), [IPAddress.Parse("192.0.2.1"), IPAddress.Parse("2001:db8::1")]);
        Check(BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(6)) == 6, "complete DNS-SD records");
        Check(Encoding.UTF8.GetString(response).Contains("p=1") && Encoding.UTF8.GetString(response).Contains("r=AAAAAAAAAAAAAAAA"), "TLS and recognition TXT");
        Check(response.AsSpan().IndexOf(IPAddress.Parse("192.0.2.1").GetAddressBytes()) >= 0, "IPv4 address record");
        var discovery = new NearbyHosts.ServiceLookup(MdnsAdvertiser.ServiceType);
        discovery.Add(response, 42, 1);
        Check(discovery.Hosts().Length == 0, "viewer discovery requires the query identifier");
        discovery.Add(response, 0, 1);
        Check(discovery.Hosts() is [{ Name: "Test host", Address: "192.0.2.1", Port: 7455 }], "viewer combines discovery records");
        var unrelated = new NearbyHosts.ServiceLookup("_other._tcp.local.");
        unrelated.Add(response, 0, 1);
        Check(unrelated.Hosts().Length == 0, "viewer filters unrelated service records");
        Check(AllTtlsZero(MdnsAdvertiser.BuildResponse(instance, target, 7455, Base64Url.Encode(new byte[12]), [IPAddress.Parse("192.0.2.1")], ttl: 0)), "all goodbye records expire");
    }

    private static async Task TlsAdmissionAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        using var host = HostIdentity.CreateEphemeral();
        using var device = HostIdentity.CreateEphemeral();
        using var other = HostIdentity.CreateEphemeral();
        using var manager = new PairingManager(host, null, "Test host");
        int sessions = 0;
        await using var server = new LanServer(host, manager, async (stream, peer, token) =>
        {
            Interlocked.Increment(ref sessions);
            await Wire.WriteAsync(stream, MessageKind.Ping, new byte[] { 42 }, token);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        await server.StartAsync(cancellationToken: ct, loopbackOnly: true);
        try
        {
            await using var unknown = await ConnectAsync(host, device, server.Port, LanServer.SessionProtocol, ct);
            Check(await ClosedAsync(unknown, ct), "unpaired session rejected");
        }
        catch (Exception error) when (error is IOException or AuthenticationException) { }
        Check(sessions == 0, "unpaired session callback blocked");
        await using (var ask = await ConnectAsync(host, device, server.Port, LanServer.PairingProtocol, ct))
        {
            await Wire.WriteAsync(ask, MessageKind.PairRequest, Wire.Encode(new PairRequest(1, "ask", "", "Test device")), ct);
            var reply = await Wire.ReadAsync(ask, 4096, ct);
            Check(reply?.Kind == MessageKind.PairResult && Wire.Decode<PairResult>(reply.Payload)?.Reason == "openOnMac", "live pairing ask");
        }
        var offer = manager.OpenPairingWindow(server.Port);
        var key = PairingCrypto.CodeKey(offer.Code.Replace(" ", ""), host.Fingerprint);
        await using (var pairing = await ConnectAsync(host, device, server.Port, LanServer.PairingProtocol, ct))
        {
            Check(pairing.IsMutuallyAuthenticated && pairing.SslProtocol == SslProtocols.Tls13, "Windows mutual TLS 1.3");
            var proof = PairingCrypto.DeviceProof(key, device.Fingerprint, host.Fingerprint);
            await Wire.WriteAsync(pairing, MessageKind.PairRequest, Wire.Encode(new PairRequest(1, "code", Base64Url.Encode(proof), "Test device")), ct);
            var reply = await Wire.ReadAsync(pairing, 4096, ct);
            var result = reply is null ? null : Wire.Decode<PairResult>(reply.Payload);
            Check(reply?.Kind == MessageKind.PairResult && result?.Ok == true && result.Proof == Base64Url.Encode(PairingCrypto.HostProof(key, host.Fingerprint, device.Fingerprint)), "live code pairing exchange");
            Check(await ClosedAsync(pairing, ct), "one reply then close");
        }
        try
        {
            await using var impostor = await ConnectAsync(host, other, server.Port, LanServer.SessionProtocol, ct);
            Check(await ClosedAsync(impostor, ct), "different key rejected after pairing");
        }
        catch (Exception error) when (error is IOException or AuthenticationException) { }
        await using (var authenticated = await ConnectAsync(host, device, server.Port, LanServer.SessionProtocol, ct))
        {
            var message = await Wire.ReadAsync(authenticated, 4096, ct);
            Check(message?.Kind == MessageKind.Ping && message.Payload.SequenceEqual(new byte[] { 42 }) && sessions == 1, "paired session admitted");
            manager.RemovePairedDevice(Base64Url.Encode(device.Fingerprint));
            Check(await ClosedAsync(authenticated, ct), "active session revoked");
        }
        try
        {
            await using var revoked = await ConnectAsync(host, device, server.Port, LanServer.SessionProtocol, ct);
            Check(await ClosedAsync(revoked, ct), "revoked key cannot reconnect");
        }
        catch (Exception error) when (error is IOException or AuthenticationException) { }
        Check(sessions == 1, "revoked key never enters a second session");
        await DeniedHandshakeAsync(host, device.Certificate, server.Port, "unknown/1", SslProtocols.Tls13, ct);
        await DeniedHandshakeAsync(host, null, server.Port, LanServer.PairingProtocol, SslProtocols.Tls13, ct);
        await DeniedHandshakeAsync(host, device.Certificate, server.Port, LanServer.PairingProtocol, SslProtocols.Tls12, ct);
        await Task.WhenAll(server.StopAsync(), server.StopAsync());
        Check(server.Port == 0, "listener stopped");
    }

    private static async Task DeniedHandshakeAsync(HostIdentity host, X509Certificate2? clientCertificate, int port, string protocol, SslProtocols tlsVersion, CancellationToken ct)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, ct);
        await using var stream = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
        try
        {
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "sill", ClientCertificates = clientCertificate is null ? [] : new X509CertificateCollection { clientCertificate },
                EnabledSslProtocols = tlsVersion, AllowTlsResume = false, ApplicationProtocols = [new(protocol)],
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                RemoteCertificateValidationCallback = (_, cert, _, _) => HostIdentity.GetFingerprint(cert) is { } fp && CryptographicOperations.FixedTimeEquals(fp, host.Fingerprint)
            }, ct);
            Check(await ClosedAsync(stream, ct), "unsupported TLS or ALPN and missing certificate rejected");
        }
        catch (Exception error) when (error is IOException or AuthenticationException) { }
    }

    internal static async Task<SslStream> ConnectAsync(HostIdentity host, HostIdentity device, int port, string protocol, CancellationToken ct)
    {
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port, ct);
            var tls = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            try
            {
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "sill", ClientCertificates = new X509CertificateCollection { device.Certificate },
                    EnabledSslProtocols = SslProtocols.Tls13, AllowTlsResume = false,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    ApplicationProtocols = [new(protocol)],
                    RemoteCertificateValidationCallback = (_, cert, _, _) => HostIdentity.GetFingerprint(cert) is { } fp && CryptographicOperations.FixedTimeEquals(fp, host.Fingerprint)
                }, ct);
                return tls;
            }
            catch { tls.Dispose(); throw; }
        }
        catch { client.Dispose(); throw; }
    }

    internal static async Task<bool> ClosedAsync(Stream stream, CancellationToken ct)
    {
        try { return await stream.ReadAsync(new byte[1], ct) == 0; }
        catch (Exception error) when (error is IOException or AuthenticationException) { return true; }
    }
    private static byte[] Query(string name)
    {
        using var stream = new MemoryStream();
        byte[] header = new byte[12]; header[5] = 1; stream.Write(header);
        foreach (var label in name.TrimEnd('.').Split('.')) { var bytes = Encoding.UTF8.GetBytes(label); stream.WriteByte((byte)bytes.Length); stream.Write(bytes); }
        stream.Write(new byte[] { 0, 0, 12, 0, 1 });
        return stream.ToArray();
    }
    private static bool AllTtlsZero(ReadOnlySpan<byte> response)
    {
        int count = BinaryPrimitives.ReadUInt16BigEndian(response[6..]), offset = 12;
        for (int record = 0; record < count; record++)
        {
            while (response[offset] != 0) offset += response[offset] + 1;
            offset++;
            if (BinaryPrimitives.ReadUInt32BigEndian(response[(offset + 4)..]) != 0) return false;
            int length = BinaryPrimitives.ReadUInt16BigEndian(response[(offset + 8)..]);
            offset += 10 + length;
        }
        return count > 0 && offset == response.Length;
    }
    private static void Check(bool value, string description) { if (!value) throw new InvalidOperationException("Networking test failed: " + description); }
    private sealed class ManualTimeProvider : TimeProvider
    {
        private long milliseconds;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => milliseconds;
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMilliseconds(milliseconds);
        public void Advance(TimeSpan value) => milliseconds += (long)value.TotalMilliseconds;
    }
}
