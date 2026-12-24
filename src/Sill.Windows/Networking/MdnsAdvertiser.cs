using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Sill.Windows.Networking;

// DNS-SD over mDNS, with interface-specific A/AAAA records and no Bonjour installation.
public sealed class MdnsAdvertiser : IAsyncDisposable
{
    public const string ServiceType = "_sill._tcp.local.";
    private const string EnumerationType = "_services._dns-sd._udp.local.";
    private readonly int port;
    private readonly string recognitionTag;
    private readonly string serviceType;
    private readonly string target;
    private readonly List<Channel> channels = [];
    private readonly List<Task> tasks = [];
    private CancellationTokenSource? stopping;
    private readonly SemaphoreSlim sending = new(1, 1);
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private bool disposed;
    private volatile bool requirePairing = true;
    public void SetRequirePairing(bool required)
    {
        requirePairing = required;
        var lifetime = stopping;
        if (lifetime is not null) _ = AnnounceChangedAsync(lifetime.Token);
    }

    private async Task AnnounceChangedAsync(CancellationToken ct)
    {
        try { await AnnounceAsync(120, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }
    public string InstanceName { get; }
    public event Action<string>? Status;

    public MdnsAdvertiser(string displayName, int port, string recognitionTag, string serviceType = ServiceType)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (Base64Url.Decode(recognitionTag)?.Length != 12) throw new ArgumentException("Invalid recognition tag.", nameof(recognitionTag));
        if (!serviceType.EndsWith("._tcp.local.", StringComparison.Ordinal) || !serviceType.StartsWith('_') || serviceType[..^12].Length is < 2 or > 16 || serviceType[1..^12].Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')) throw new ArgumentException("Use a DNS-SD TCP service type.", nameof(serviceType));
        this.port = port; this.recognitionTag = recognitionTag; this.serviceType = serviceType;
        var suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        var label = PairingManager.CleanLabel(displayName, "Sill for Windows").Replace('.', ' ');
        while (Encoding.UTF8.GetByteCount(label) > 43) label = label[..^1];
        InstanceName = label + " (" + suffix + ")." + serviceType;
        target = "sill-" + suffix + ".local.";
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        await lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (stopping is not null) throw new InvalidOperationException("Discovery is already running.");
            stopping = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (adapter.OperationalStatus != OperationalStatus.Up || !adapter.SupportsMulticast || adapter.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.FastEthernetT)) continue;
                    var properties = adapter.GetIPProperties();
                    var addresses = properties.UnicastAddresses.Select(a => a.Address).Where(a => !IPAddress.IsLoopback(a) && !a.IsIPv6Multicast).ToArray();
                    var v4 = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                    if (v4 is not null) TryAddChannel(AddressFamily.InterNetwork, v4, properties.GetIPv4Properties()?.Index ?? 0, addresses);
                    var v6 = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetworkV6);
                    if (v6 is not null) TryAddChannel(AddressFamily.InterNetworkV6, v6, properties.GetIPv6Properties()?.Index ?? 0, addresses);
                }
                if (channels.Count == 0) throw new SocketException((int)SocketError.NetworkUnreachable);
                foreach (var channel in channels) tasks.Add(ReceiveAsync(channel, stopping.Token));
                await AnnounceAsync(120, stopping.Token).ConfigureAwait(false);
                tasks.Add(AnnouncementsAsync(stopping.Token));
            }
            catch (Exception error)
            {
                await StopCoreAsync().ConfigureAwait(false);
                if (error is NetworkInformationException) throw new IOException("Network interface information is unavailable.", error);
                throw;
            }
        }
        finally { lifecycle.Release(); }
    }

    private void TryAddChannel(AddressFamily family, IPAddress address, int index, IPAddress[] addresses)
    {
        Socket? socket = null;
        try
        {
            socket = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
            socket.ExclusiveAddressUse = false;
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            if (family == AddressFamily.InterNetwork)
            {
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
                socket.Bind(new IPEndPoint(IPAddress.Any, 5353));
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(IPAddress.Parse("224.0.0.251"), address));
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
            }
            else
            {
                socket.DualMode = false;
                socket.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.PacketInformation, true);
                socket.Bind(new IPEndPoint(IPAddress.IPv6Any, 5353));
                socket.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.AddMembership, new IPv6MulticastOption(IPAddress.Parse("ff02::fb"), index));
                socket.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.MulticastInterface, index);
                socket.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.HopLimit, 255);
            }
            var destination = family == AddressFamily.InterNetwork ? IPAddress.Parse("224.0.0.251") : new IPAddress(IPAddress.Parse("ff02::fb").GetAddressBytes(), index);
            channels.Add(new Channel(socket, index, addresses, new IPEndPoint(destination, 5353)));
        }
        catch (Exception error) when (error is SocketException or NetworkInformationException)
        { socket?.Dispose(); Status?.Invoke("Discovery could not use one network interface."); }
    }

    private async Task ReceiveAsync(Channel channel, CancellationToken ct)
    {
        var buffer = new byte[9000];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                EndPoint sender = new IPEndPoint(channel.Socket.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any, 0);
                var received = await channel.Socket.ReceiveMessageFromAsync(buffer, SocketFlags.None, sender, ct).ConfigureAwait(false);
                if (received.PacketInformation.Interface != channel.Index || received.RemoteEndPoint is not IPEndPoint remote) continue;
                var packet = buffer.AsMemory(0, received.ReceivedBytes);
                if (!IsRelevantQuery(packet.Span, InstanceName, target, out bool unicast, serviceType)) continue;
                if (!channel.Addresses.Any(local => LanAddressPolicy.IsAllowed(remote.Address, local))) continue;
                await sending.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    // Limit response frequency per interface, including queries with many questions.
                    if (Environment.TickCount64 - channel.LastReply < 100) continue;
                    channel.LastReply = Environment.TickCount64;
                    bool legacy = remote.Port != 5353;
                    var response = BuildResponse(InstanceName, target, port, recognitionTag, channel.Addresses, legacy ? 10u : 120u, serviceType, cacheFlush: !legacy, requirePairing: requirePairing);
                    if (legacy) response = LegacyResponse(response, packet.Span);
                    await channel.Socket.SendToAsync(response, SocketFlags.None, unicast || remote.Port != 5353 ? remote : channel.Destination, ct).ConfigureAwait(false);
                }
                finally { sending.Release(); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested) { }
        catch (SocketException) when (ct.IsCancellationRequested) { }
        catch (SocketException) { Status?.Invoke("Discovery stopped on one network interface. Manual IP connections remain available."); }
    }

    private async Task AnnouncementsAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                await AnnounceAsync(120, ct).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task AnnounceAsync(uint ttl, CancellationToken ct)
    {
        await sending.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var channel in channels)
            {
                try { await channel.Socket.SendToAsync(BuildResponse(InstanceName, target, port, recognitionTag, channel.Addresses, ttl, serviceType, requirePairing: requirePairing), SocketFlags.None, channel.Destination, ct).ConfigureAwait(false); }
                catch (SocketException) { Status?.Invoke("A discovery announcement could not be sent. Manual IP connections remain available."); }
            }
        }
        finally { sending.Release(); }
    }

    public static bool IsRelevantQuery(ReadOnlySpan<byte> bytes, string instance, string target, out bool unicast, string serviceType = ServiceType)
    {
        unicast = false;
        if (bytes.Length < 12 || (bytes[2] & 0x80) != 0) return false;
        int count = BinaryPrimitives.ReadUInt16BigEndian(bytes[4..]);
        if (count is 0 or > 64) return false;
        int offset = 12; bool relevant = false;
        for (int q = 0; q < count; q++)
        {
            if (!TryReadName(bytes, ref offset, out var name) || offset + 4 > bytes.Length) return false;
            int type = BinaryPrimitives.ReadUInt16BigEndian(bytes[offset..]);
            int klass = BinaryPrimitives.ReadUInt16BigEndian(bytes[(offset + 2)..]); offset += 4;
            if ((klass & 0x7fff) != 1 || type is not (1 or 12 or 16 or 28 or 33 or 255)) continue;
            if (name.Equals(serviceType, StringComparison.OrdinalIgnoreCase) || name.Equals(instance, StringComparison.OrdinalIgnoreCase) || name.Equals(target, StringComparison.OrdinalIgnoreCase) || name.Equals(EnumerationType, StringComparison.OrdinalIgnoreCase))
            { relevant = true; unicast |= (klass & 0x8000) != 0; }
        }
        return relevant;
    }

    internal static bool TryReadName(ReadOnlySpan<byte> packet, ref int offset, out string name)
    {
        name = ""; var labels = new List<string>(); int cursor = offset, end = -1, length = 0;
        for (int steps = 0; steps < 128; steps++)
        {
            if (cursor >= packet.Length) return false;
            int size = packet[cursor++];
            if (size == 0) { offset = end < 0 ? cursor : end; name = string.Join('.', labels) + "."; return true; }
            if ((size & 0xc0) == 0xc0)
            {
                if (cursor >= packet.Length) return false;
                int pointer = ((size & 0x3f) << 8) | packet[cursor++];
                if (pointer >= cursor - 2) return false;
                if (end < 0) end = cursor;
                cursor = pointer; continue;
            }
            if (size > 63 || cursor + size > packet.Length || (length += size + 1) > 255) return false;
            labels.Add(Encoding.UTF8.GetString(packet.Slice(cursor, size))); cursor += size;
        }
        return false;
    }

    private static byte[] LegacyResponse(byte[] response, ReadOnlySpan<byte> query)
    {
        int count = BinaryPrimitives.ReadUInt16BigEndian(query[4..]), offset = 12;
        for (int i = 0; i < count; i++)
        {
            if (!TryReadName(query, ref offset, out _) || offset + 4 > query.Length) throw new InvalidDataException("Invalid DNS question.");
            offset += 4;
        }
        var result = new byte[response.Length + offset - 12];
        response.AsSpan(0, 12).CopyTo(result);
        query[..2].CopyTo(result);
        query.Slice(4, 2).CopyTo(result.AsSpan(4));
        query.Slice(12, offset - 12).CopyTo(result.AsSpan(12));
        response.AsSpan(12).CopyTo(result.AsSpan(offset));
        return result;
    }

    public static byte[] BuildResponse(string instance, string target, int port, string tag, IEnumerable<IPAddress> addresses, uint ttl = 120, string serviceType = ServiceType, bool cacheFlush = true, bool requirePairing = true)
    {
        var records = new List<byte[]>();
        records.Add(Record(EnumerationType, 12, Name(serviceType), ttl, false));
        records.Add(Record(serviceType, 12, Name(instance), ttl, false));
        using (var srv = new MemoryStream())
        { Put16(srv, 0); Put16(srv, 0); Put16(srv, port); srv.Write(Name(target)); records.Add(Record(instance, 33, srv.ToArray(), ttl, cacheFlush)); }
        using (var txt = new MemoryStream())
        {
            foreach (var text in new[] { requirePairing ? "p=1" : "p=0", "r=" + tag }) { var value = Encoding.UTF8.GetBytes(text); txt.WriteByte(checked((byte)value.Length)); txt.Write(value); }
            records.Add(Record(instance, 16, txt.ToArray(), ttl, cacheFlush));
        }
        foreach (var address in addresses.Distinct().Take(16)) records.Add(Record(target, address.AddressFamily == AddressFamily.InterNetwork ? 1 : 28, address.GetAddressBytes(), ttl, cacheFlush));
        using var response = new MemoryStream();
        Put16(response, 0); Put16(response, 0x8400); Put16(response, 0); Put16(response, records.Count); Put16(response, 0); Put16(response, 0);
        foreach (var record in records) response.Write(record);
        return response.ToArray();
    }

    private static byte[] Record(string name, int type, byte[] value, uint ttl, bool unique)
    {
        using var stream = new MemoryStream(); stream.Write(Name(name)); Put16(stream, type); Put16(stream, unique ? 0x8001 : 1);
        Span<byte> time = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(time, ttl); stream.Write(time);
        Put16(stream, value.Length); stream.Write(value); return stream.ToArray();
    }
    private static byte[] Name(string name)
    {
        using var stream = new MemoryStream();
        foreach (var label in name.TrimEnd('.').Split('.'))
        { var bytes = Encoding.UTF8.GetBytes(label); if (bytes.Length is 0 or > 63) throw new ArgumentException("A DNS label contains 1 to 63 bytes."); stream.WriteByte((byte)bytes.Length); stream.Write(bytes); }
        stream.WriteByte(0); if (stream.Length > 255) throw new ArgumentException("The DNS name exceeds 255 bytes."); return stream.ToArray();
    }
    private static void Put16(Stream stream, int value) { Span<byte> bytes = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(bytes, checked((ushort)value)); stream.Write(bytes); }

    public async ValueTask DisposeAsync()
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try { disposed = true; await StopCoreAsync().ConfigureAwait(false); }
        finally { lifecycle.Release(); }
    }

    private async Task StopCoreAsync()
    {
        if (stopping is null) return;
        stopping.Cancel();
        using (var goodbye = new CancellationTokenSource(TimeSpan.FromSeconds(1)))
        { try { await AnnounceAsync(0, goodbye.Token).ConfigureAwait(false); } catch (OperationCanceledException) { } }
        foreach (var channel in channels) channel.Socket.Dispose();
        await Task.WhenAll(tasks).ConfigureAwait(false);
        channels.Clear(); tasks.Clear(); stopping.Dispose(); stopping = null;
    }

    private sealed class Channel(Socket socket, int index, IPAddress[] addresses, IPEndPoint destination)
    {
        public Socket Socket { get; } = socket;
        public int Index { get; } = index;
        public IPAddress[] Addresses { get; } = addresses;
        public IPEndPoint Destination { get; } = destination;
        public long LastReply;
    }
}
