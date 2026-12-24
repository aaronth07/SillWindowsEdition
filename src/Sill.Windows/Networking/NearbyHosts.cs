using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Sill.Windows.Networking;

internal sealed record NearbyHost(string Name, string Address, int Port, string? Instance = null);

internal static class NearbyHosts
{
    internal static async Task<NearbyHost[]> FindAsync(CancellationToken ct, string service = MdnsAdvertiser.ServiceType)
    {
        var probes = new List<Task<IReadOnlyList<NearbyHost>>>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces().Where(adapter =>
            adapter.OperationalStatus == OperationalStatus.Up && adapter.SupportsMulticast && adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback))
        {
            var ips = adapter.GetIPProperties();
            foreach (var local in ips.UnicastAddresses.Select(entry => entry.Address)
                .Where(address => !IPAddress.IsLoopback(address)).DistinctBy(address => address.AddressFamily))
            {
                int index = local.AddressFamily == AddressFamily.InterNetwork ? ips.GetIPv4Properties()?.Index ?? 0 : ips.GetIPv6Properties()?.Index ?? 0;
                probes.Add(ProbeAsync(local, index, service, ct));
            }
        }
        var replies = await Task.WhenAll(probes).ConfigureAwait(false);
        return replies.SelectMany(rows => rows).DistinctBy(host => (host.Name, host.Address, host.Port))
            .OrderBy(host => host.Name, StringComparer.CurrentCultureIgnoreCase).Take(128).ToArray();
    }

    private static async Task<IReadOnlyList<NearbyHost>> ProbeAsync(IPAddress local, int index, string service, CancellationToken ct)
    {
        using var end = CancellationTokenSource.CreateLinkedTokenSource(ct);
        end.CancelAfter(TimeSpan.FromSeconds(3));
        var lookup = new ServiceLookup(service);
        try
        {
            using var socket = new Socket(local.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            bool ipv4 = local.AddressFamily == AddressFamily.InterNetwork;
            var destination = new IPEndPoint(ipv4 ? IPAddress.Parse("224.0.0.251") :
                new IPAddress(IPAddress.Parse("ff02::fb").GetAddressBytes(), index), 5353);
            socket.Bind(new IPEndPoint(local, 0));
            if (ipv4) socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.GetAddressBytes());
            else socket.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.MulticastInterface, index);
            socket.SetSocketOption(ipv4 ? SocketOptionLevel.IP : SocketOptionLevel.IPv6, SocketOptionName.MulticastTimeToLive, 255);
            ushort id = (ushort)RandomNumberGenerator.GetInt32(1, 65536);
            var packet = new byte[9000];
            var sent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                await socket.SendToAsync(Question(id, service, 12), SocketFlags.None, destination, end.Token).ConfigureAwait(false);
                using var interval = CancellationTokenSource.CreateLinkedTokenSource(end.Token);
                interval.CancelAfter(TimeSpan.FromMilliseconds(950));
                sent.Clear();
                try
                {
                    while (true)
                    {
                        var result = await socket.ReceiveFromAsync(packet, SocketFlags.None, new IPEndPoint(ipv4 ? IPAddress.Any : IPAddress.IPv6Any, 0), interval.Token).ConfigureAwait(false);
                        if (result.RemoteEndPoint is not IPEndPoint { Port: 5353 } remote || !LanAddressPolicy.IsAllowed(remote.Address, local)) continue;
                        lookup.Add(packet.AsSpan(0, result.ReceivedBytes), id, index);
                        foreach (var instance in lookup.Unresolved.Where(sent.Add))
                            await socket.SendToAsync(Question(id, instance, 33), SocketFlags.None, destination, interval.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (!end.IsCancellationRequested) { }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (SocketException) when (!ct.IsCancellationRequested) { }
        ct.ThrowIfCancellationRequested();
        return lookup.Hosts();
    }

    private static byte[] Question(ushort id, string name, ushort type)
    {
        using var stream = new MemoryStream();
        var header = new byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(header, id);
        header[5] = 1;
        stream.Write(header);
        foreach (var label in name.TrimEnd('.').Split('.'))
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            if (bytes.Length is 0 or > 63) return [];
            stream.WriteByte((byte)bytes.Length);
            stream.Write(bytes);
        }
        stream.Write([0, (byte)(type >> 8), (byte)type, 0, 1]);
        return stream.ToArray();
    }

    internal sealed class ServiceLookup(string service)
    {
        private readonly HashSet<string> instances = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (string Target, int Port)> endpoints = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, IPAddress> addresses = new(StringComparer.OrdinalIgnoreCase);
        internal IEnumerable<string> Unresolved => instances.Where(name => !endpoints.ContainsKey(name));

        internal void Add(ReadOnlySpan<byte> packet, ushort id, int index)
        {
            if (packet.Length < 12 || BinaryPrimitives.ReadUInt16BigEndian(packet) != id ||
                (BinaryPrimitives.ReadUInt16BigEndian(packet[2..]) & 0xfa0f) != 0x8000) return;
            int questions = BinaryPrimitives.ReadUInt16BigEndian(packet[4..]);
            int records = BinaryPrimitives.ReadUInt16BigEndian(packet[6..]) + BinaryPrimitives.ReadUInt16BigEndian(packet[8..]) +
                BinaryPrimitives.ReadUInt16BigEndian(packet[10..]);
            if (questions > 32 || records > 256) return;
            int offset = 12;
            for (int i = 0; i < questions; i++)
            {
                if (!MdnsAdvertiser.TryReadName(packet, ref offset, out _) || offset + 4 > packet.Length) return;
                offset += 4;
            }
            for (int i = 0; i < records; i++)
            {
                if (!MdnsAdvertiser.TryReadName(packet, ref offset, out var owner) || offset + 10 > packet.Length) return;
                int type = BinaryPrimitives.ReadUInt16BigEndian(packet[offset..]);
                int recordClass = BinaryPrimitives.ReadUInt16BigEndian(packet[(offset + 2)..]) & 0x7fff;
                uint ttl = BinaryPrimitives.ReadUInt32BigEndian(packet[(offset + 4)..]);
                int length = BinaryPrimitives.ReadUInt16BigEndian(packet[(offset + 8)..]);
                offset += 10;
                int end = offset + length;
                if (end > packet.Length) return;
                if (recordClass == 1 && ttl > 0)
                {
                    int start = offset;
                    if (type == 12 && owner.Equals(service, StringComparison.OrdinalIgnoreCase) && instances.Count < 128 &&
                        MdnsAdvertiser.TryReadName(packet, ref start, out var name) && start == end && name.EndsWith("." + service, StringComparison.OrdinalIgnoreCase))
                        instances.Add(name);
                    else if (type == 33 && length >= 7 && endpoints.Count < 256 && owner.EndsWith("." + service, StringComparison.OrdinalIgnoreCase))
                    {
                        int port = BinaryPrimitives.ReadUInt16BigEndian(packet[(start + 4)..]);
                        start += 6;
                        if (port != 0 && MdnsAdvertiser.TryReadName(packet, ref start, out var target) && start == end && target.EndsWith(".local.", StringComparison.OrdinalIgnoreCase))
                            endpoints[owner] = (target, port);
                    }
                    else if ((type == 1 && length == 4 || type == 28 && length == 16) && addresses.Count < 256)
                    {
                        var ip = new IPAddress(packet.Slice(offset, length));
                        if (ip.IsIPv6LinkLocal) ip.ScopeId = index;
                        if (type == 1 || !addresses.ContainsKey(owner)) addresses[owner] = ip;
                    }
                }
                offset = end;
            }
        }

        internal NearbyHost[] Hosts() => instances.Where(endpoints.ContainsKey).Select(instance =>
        {
            var (target, port) = endpoints[instance];
            var name = PairingManager.CleanLabel(instance[..^(service.Length + 1)], "Sill host");
            var address = addresses.TryGetValue(target, out var ip) ? ip.ToString() : target.TrimEnd('.');
            return new NearbyHost(name, address, port, instance);
        }).ToArray();
    }
}
