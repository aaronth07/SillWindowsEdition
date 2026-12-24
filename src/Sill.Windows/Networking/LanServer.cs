using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Sill.Windows.Protocol;

namespace Sill.Windows.Networking;

public sealed record AuthenticatedPeer(string Fingerprint, string Name, IPEndPoint RemoteEndPoint, bool RemoteRoute = true, bool Paired = true);

public sealed class LanServer : IAsyncDisposable
{
    public const string SessionProtocol = "sill/1";
    public const string PairingProtocol = "sill-pair/1";
    private readonly HostIdentity identity;
    private readonly PairingManager pairing;
    private readonly Func<Stream, AuthenticatedPeer, CancellationToken, Task> sessionHandler;
    private readonly ConcurrentDictionary<TcpClient, Connection> connections = new();
    private readonly ConcurrentDictionary<long, Task> handlers = new();
    private readonly object admissionLock = new();
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private readonly Dictionary<string, Admission> admission = new(StringComparer.Ordinal);
    private TcpListener? listener;
    private CancellationTokenSource? stopping;
    private Task? accepting;
    private long nextHandler;
    private int pendingCount;
    private int sessionCount;
    private bool disposed;
    private RemoteAccessSettings remoteSettings = new();
    private bool requirePairing = true;
    public bool RequirePairing { get { lock (admissionLock) return requirePairing; } }
    public void SetRequirePairing(bool required)
    {
        lock (admissionLock)
        {
            requirePairing = required;
            if (required)
                foreach (var pair in connections)
                    if (pair.Value.Active && !pair.Value.Paired) Cancel(pair.Key, pair.Value);
        }
    }
    public RemoteAccessSettings RemoteSettings => Volatile.Read(ref remoteSettings);
    // Tests can simulate a routed peer using an isolated loopback TLS connection.
    internal Func<IPAddress, IPAddress, bool> IsLanRoute { get; set; } = LanAddressPolicy.IsAllowed;
    public void SetRemoteAccess(RemoteAccessSettings settings)
    {
        settings = settings.Validate();
        Volatile.Write(ref remoteSettings, settings);
        lock (admissionLock)
            foreach (var pair in connections)
                if (pair.Value.RemoteRoute && !settings.Allows(pair.Value.Address))
                    Cancel(pair.Key, pair.Value);
    }
    private static void Cancel(TcpClient client, Connection connection)
    {
        try { connection.Cancellation.Cancel(); } catch (ObjectDisposedException) { }
        client.Dispose();
    }
    public int Port { get; private set; }
    public event Action<string>? Status;
    internal event Action<Exception>? ConnectionError;

    public LanServer(HostIdentity identity, PairingManager pairing, Func<Stream, AuthenticatedPeer, CancellationToken, Task> sessionHandler)
    {
        this.identity = identity;
        this.pairing = pairing;
        this.sessionHandler = sessionHandler;
        pairing.DeviceRemoved += OnDeviceRemoved;
    }

    public async Task StartAsync(int port = 0, CancellationToken cancellationToken = default, bool loopbackOnly = false)
    {
        await lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (listener is not null) throw new InvalidOperationException("The LAN listener is already running.");
            if (port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
            stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            listener = new TcpListener(loopbackOnly ? IPAddress.Loopback : IPAddress.IPv6Any, port);
            if (!loopbackOnly) listener.Server.DualMode = true;
            try { listener.Start(32); }
            catch { listener = null; stopping.Dispose(); stopping = null; throw; }
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            accepting = AcceptAsync(stopping.Token);
        }
        finally { lifecycle.Release(); }
    }

    private async Task AcceptAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await listener!.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                var remote = (IPEndPoint)client.Client.RemoteEndPoint!;
                var local = (IPEndPoint)client.Client.LocalEndPoint!;
                string source = SourceGroup(remote.Address);
                bool remoteRoute = !IsLanRoute(remote.Address, local.Address);
                if ((remoteRoute && !RemoteSettings.Allows(remote.Address)) || !TryTakePlace(source)) { client.Dispose(); continue; }
                try
                {
                    client.NoDelay = true;
                    client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                    client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 5);
                    client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 2);
                    client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
                }
                catch (SocketException) { client.Dispose(); ReleasePlace(source, failed: true); continue; }
                var connection = new Connection(CancellationTokenSource.CreateLinkedTokenSource(ct), remote.Address, remoteRoute);
                lock (admissionLock)
                {
                    connections[client] = connection;
                    if (remoteRoute && !RemoteSettings.Allows(remote.Address)) Cancel(client, connection);
                }
                long id = Interlocked.Increment(ref nextHandler);
                var task = HandleAsync(client, connection, remote, local, source);
                handlers[id] = task;
                _ = task.ContinueWith(_ => handlers.TryRemove(id, out var ignored), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (SocketException) when (ct.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested) { }
    }

    private async Task HandleAsync(TcpClient client, Connection connection, IPEndPoint remote, IPEndPoint local, string source)
    {
        bool holdsPlace = true, session = false, success = false;
        try
        {
            using (client)
            using (var tls = new SslStream(client.GetStream(), leaveInnerStreamOpen: false))
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(connection.Cancellation.Token))
            {
                handshake.CancelAfter(TimeSpan.FromSeconds(4));
                byte[]? peerFingerprint = null;
                var options = new SslServerAuthenticationOptions
                {
                    ServerCertificate = identity.Certificate,
                    ClientCertificateRequired = true,
                    EnabledSslProtocols = SslProtocols.Tls13,
                    AllowRenegotiation = false,
                    AllowTlsResume = false,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    CertificateChainPolicy = new X509ChainPolicy { RevocationMode = X509RevocationMode.NoCheck, DisableCertificateDownloads = true },
                    ApplicationProtocols = [new(SessionProtocol), new(PairingProtocol)],
                    RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    {
                        try { peerFingerprint = HostIdentity.GetFingerprint(certificate); return peerFingerprint is not null; }
                        catch (CryptographicException) { return false; }
                    }
                };
                await tls.AuthenticateAsServerAsync(options, handshake.Token).ConfigureAwait(false);
                if (peerFingerprint is null || !tls.IsMutuallyAuthenticated || tls.SslProtocol != SslProtocols.Tls13 || (connection.RemoteRoute && !RemoteSettings.Allows(remote.Address))) return;
                var protocol = tls.NegotiatedApplicationProtocol.ToString();
                connection.Fingerprint = Base64Url.Encode(peerFingerprint);
                if (protocol == PairingProtocol)
                {
                    if (connection.RemoteRoute) return;
                    using var exchange = CancellationTokenSource.CreateLinkedTokenSource(connection.Cancellation.Token);
                    exchange.CancelAfter(TimeSpan.FromSeconds(4));
                    var message = await Wire.ReadAsync(tls, 4096, exchange.Token).ConfigureAwait(false);
                    if (message?.Kind != MessageKind.PairRequest) return;
                    var request = JsonSerializer.Deserialize<PairRequest>(message.Payload, NetworkJson.Options);
                    if (request is null) return;
                    var result = pairing.HandleRequest(request, peerFingerprint, source);
                    await Wire.WriteAsync(tls, MessageKind.PairResult, JsonSerializer.SerializeToUtf8Bytes(result, NetworkJson.Options), exchange.Token).ConfigureAwait(false);
                    success = result.Ok || result.Reason is "shown" or "openOnMac";
                    await tls.ShutdownAsync().WaitAsync(exchange.Token).ConfigureAwait(false);
                    return;
                }
                if (protocol != SessionProtocol) return;
                var device = pairing.FindDevice(peerFingerprint);
                lock (admissionLock)
                    if (device is null && (requirePairing || connection.RemoteRoute || !IsPrivateOrLoopback(remote.Address))) return;
                if (Interlocked.Increment(ref sessionCount) > 8)
                {
                    Interlocked.Decrement(ref sessionCount);
                    using var refusal = CancellationTokenSource.CreateLinkedTokenSource(connection.Cancellation.Token);
                    refusal.CancelAfter(TimeSpan.FromSeconds(1));
                    await Wire.WriteAsync(tls, MessageKind.Goodbye, Wire.Encode(new { reason = "busy" }), refusal.Token).ConfigureAwait(false);
                    return;
                }
                session = true;
                ReleasePlace(source, failed: false); holdsPlace = false;
                lock (admissionLock)
                {
                    bool paired = pairing.IsPaired(peerFingerprint);
                    if ((!paired && (requirePairing || connection.RemoteRoute || !IsPrivateOrLoopback(remote.Address))) ||
                        (connection.RemoteRoute && !RemoteSettings.Allows(remote.Address))) return;
                    // Bound active sessions per source as well as total sessions.
                    if (connection.RemoteRoute && connections.Values.Count(c => c.RemoteRoute && c.Active && SourceGroup(c.Address) == source) >= 2) return;
                    connection.Active = true;
                    connection.Paired = paired;
                }
                connection.Cancellation.Token.ThrowIfCancellationRequested();
                success = true;
                await sessionHandler(tls, new AuthenticatedPeer(Base64Url.Encode(peerFingerprint), device?.Name ?? "Unpaired device", remote, connection.RemoteRoute, connection.Paired), connection.Cancellation.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or SocketException or AuthenticationException or CryptographicException or JsonException or InvalidDataException)
        { ConnectionError?.Invoke(error); Status?.Invoke("A network connection ended: " + error.GetType().Name + "."); }
        catch (Exception error) { ConnectionError?.Invoke(error); Status?.Invoke("A session ended: " + error.GetType().Name + "."); }
        finally
        {
            if (holdsPlace) ReleasePlace(source, failed: !success);
            if (session) Interlocked.Decrement(ref sessionCount);
            connections.TryRemove(client, out _);
            connection.Cancellation.Dispose();
        }
    }

    private bool TryTakePlace(string source)
    {
        lock (admissionLock)
        {
            double now = Environment.TickCount64 / 1000.0;
            foreach (var key in admission.Where(p => p.Value.Pending == 0 && now - p.Value.LastSeen > 300).Select(p => p.Key).ToArray()) admission.Remove(key);
            if (pendingCount >= 8 || (!admission.ContainsKey(source) && admission.Count >= 1024)) return false;
            if (!admission.TryGetValue(source, out var state)) admission[source] = state = new Admission();
            if (state.Pending >= 2 || now < state.BlockedUntil) return false;
            state.Pending++; pendingCount++; state.LastSeen = now;
            return true;
        }
    }

    private void ReleasePlace(string source, bool failed)
    {
        lock (admissionLock)
        {
            var state = admission[source];
            state.Pending--; pendingCount--;
            double now = Environment.TickCount64 / 1000.0;
            state.LastSeen = now;
            state.Failures.RemoveAll(time => now - time >= 60);
            if (failed)
            {
                state.Failures.Add(now);
                if (state.Failures.Count >= 5) state.BlockedUntil = now + 300;
            }
            else { state.Failures.Clear(); state.BlockedUntil = 0; }
        }
    }

    public static string SourceGroup(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetwork) return address.ToString();
        var bytes = address.GetAddressBytes();
        bytes.AsSpan(8).Clear();
        return new IPAddress(bytes, address.IsIPv6LinkLocal ? address.ScopeId : 0) + "/64";
    }

    private static bool IsPrivateOrLoopback(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return IPAddress.IsLoopback(address) || LanAddressPolicy.IsPrivateOrLinkLocal(address);
    }

    private void OnDeviceRemoved(string fingerprint)
    {
        foreach (var pair in connections)
            if (pair.Value.Fingerprint == fingerprint)
            {
                try { pair.Value.Cancellation.Cancel(); } catch (ObjectDisposedException) { }
                pair.Key.Dispose();
            }
    }

    public async Task StopAsync()
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try { await StopCoreAsync().ConfigureAwait(false); }
        finally { lifecycle.Release(); }
    }

    private async Task StopCoreAsync()
    {
        if (stopping is null) return;
        stopping.Cancel(); listener?.Stop();
        foreach (var connection in connections) connection.Key.Dispose();
        if (accepting is not null) await accepting.ConfigureAwait(false);
        await Task.WhenAll(handlers.Values).ConfigureAwait(false);
        listener = null; accepting = null; stopping.Dispose(); stopping = null; Port = 0;
    }

    public async ValueTask DisposeAsync()
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            disposed = true;
            pairing.DeviceRemoved -= OnDeviceRemoved;
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally { lifecycle.Release(); }
    }
    private sealed class Connection(CancellationTokenSource cancellation, IPAddress address, bool remoteRoute)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public volatile string? Fingerprint;
        public IPAddress Address { get; } = address;
        public bool RemoteRoute { get; } = remoteRoute;
        public bool Active;
        public bool Paired;
    }
    private sealed class Admission
    {
        public int Pending;
        public double LastSeen, BlockedUntil;
        public List<double> Failures { get; } = [];
    }
}

public static class LanAddressPolicy
{
    public static bool IsAllowed(IPAddress remote, IPAddress local)
    {
        try { return IsAllowedCore(remote, local); }
        catch (NetworkInformationException) { return false; }
    }

    private static bool IsAllowedCore(IPAddress remote, IPAddress local)
    {
        if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
        if (local.IsIPv4MappedToIPv6) local = local.MapToIPv4();
        if (IPAddress.IsLoopback(remote)) return true;
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up) continue;
            var addresses = adapter.GetIPProperties().UnicastAddresses;
            // Winsock may return a link-local endpoint without the scope carried by the
            // interface table. Match its bytes, then check every supplied scope explicitly.
            bool arrival = addresses.Any(a => a.Address.AddressFamily == local.AddressFamily && a.Address.GetAddressBytes().AsSpan().SequenceEqual(local.GetAddressBytes()));
            if (!arrival) continue;
            if (local.AddressFamily == AddressFamily.InterNetworkV6)
            {
                int index = adapter.GetIPProperties().GetIPv6Properties()?.Index ?? 0;
                if (!MatchesScope(remote, local, index)) continue;
            }
            if (adapter.NetworkInterfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp or NetworkInterfaceType.Loopback) return false;
            if (adapter.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.FastEthernetT)) return false;
            return addresses.Any(a => a.Address.AddressFamily == remote.AddressFamily && ContainsPrefix(a.Address, a.PrefixLength, remote));
        }
        return false;
    }

    internal static bool MatchesScope(IPAddress remote, IPAddress local, int interfaceIndex)
        => (!local.IsIPv6LinkLocal || local.ScopeId == 0 || local.ScopeId == interfaceIndex)
        && (!remote.IsIPv6LinkLocal || remote.ScopeId == 0 || remote.ScopeId == interfaceIndex);

    public static bool IsPrivateOrLinkLocal(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var b = address.GetAddressBytes();
        if (b.Length == 4) return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
        return address.IsIPv6LinkLocal || (b[0] & 0xfe) == 0xfc;
    }

    public static bool ContainsPrefix(IPAddress network, int bits, IPAddress address)
    {
        var a = network.GetAddressBytes(); var b = address.GetAddressBytes();
        if (a.Length != b.Length || bits < 0 || bits > a.Length * 8) return false;
        int whole = bits / 8, remainder = bits % 8;
        return a.AsSpan(0, whole).SequenceEqual(b.AsSpan(0, whole)) && (remainder == 0 || (a[whole] & (255 << (8 - remainder))) == (b[whole] & (255 << (8 - remainder))));
    }
}
