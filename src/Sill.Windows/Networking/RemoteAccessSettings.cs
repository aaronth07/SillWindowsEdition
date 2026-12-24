using System.Net;
using System.Text.Json;

namespace Sill.Windows.Networking;

public sealed record RemoteAddress(string Host, int? Port, string Kind, string Via);
public sealed record RemoteAccessSettings(bool Enabled = false, bool Internet = false, string Address = "", int? Port = null, string Kind = "vpn")
{
    public RemoteAccessSettings Validate()
    {
        string host = (Address ?? "").Trim();
        if (host.Length > 253 || (host.Length > 0 && Uri.CheckHostName(host) == UriHostNameType.Unknown) ||
            host.Any(char.IsWhiteSpace) || host.Contains('%') || Port is < 1 or > 65535 || Kind is not ("vpn" or "internet"))
            throw new ArgumentException("Enter a host name or IP address without a scheme, path, or port. Enter the port separately.");
        if (Enabled && host.Length == 0) throw new ArgumentException("Enter the VPN or remote address devices should use.");
        if (Enabled && Kind == "internet" && !Internet) throw new ArgumentException("Allow internet connections to use an internet address.");
        return this with { Address = host };
    }

    public IReadOnlyList<RemoteAddress> Addresses => Enabled && Address.Length > 0
        ? [new(Address, Port, Kind, Kind == "vpn" ? "VPN address" : "Address name")] : [];

    internal bool Allows(IPAddress address) => Enabled && (Internet || IsVpnAddress(address));
    internal static bool IsVpnAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        return LanAddressPolicy.IsPrivateOrLinkLocal(address) || (bytes.Length == 4 && bytes[0] == 100 && bytes[1] is >= 64 and <= 127);
    }
}

// Kept outside protocol HostSettings so a viewer cannot enable remote access.
public sealed class RemoteAccessPreferences
{
    private readonly string? path;
    public RemoteAccessSettings Current { get; private set; } = new();
    public string? Error { get; private set; }
    public RemoteAccessPreferences(string? stateDirectory)
    {
        path = stateDirectory is null ? null : Path.Combine(stateDirectory, "remote-access.dpapi");
        if (path is null || !File.Exists(path)) return;
        try { Current = (JsonSerializer.Deserialize<RemoteAccessSettings>(SecretFile.Read(path)) ?? new()).Validate(); }
        catch (Exception error) when (error is IOException or System.Security.Cryptography.CryptographicException or JsonException or ArgumentException)
        { Error = "Remote access settings could not be read. Remote access is off."; }
    }
    public void Save(RemoteAccessSettings value)
    {
        value = value.Validate();
        if (path is not null) SecretFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(value));
        Current = value;
        Error = null;
    }
}
