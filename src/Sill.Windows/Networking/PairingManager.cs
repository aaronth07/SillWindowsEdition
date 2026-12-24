using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sill.Windows.Networking;

public sealed record PairingOffer(string Code, string Link, DateTimeOffset ExpiresAt);
public sealed record PairedDevice(string Fingerprint, string Name, string? Model, double PairedAt, string Method);
public sealed record PairRequest(
    [property: JsonPropertyName("v")] int Version,
    [property: JsonPropertyName("method")] string Method,
    [property: JsonPropertyName("proof")] string Proof,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("model")] string? Model = null,
    [property: JsonPropertyName("cable")] bool? Cable = null);

public sealed record PairResult
{
    public bool Ok { get; init; }
    public string? Proof { get; init; }
    public string? MacID { get; init; }
    public string? Name { get; init; }
    public string? RecognitionKey { get; init; }
    public string? HostPlatform { get; init; }
    public string? Reason { get; init; }
    public int? TriesLeft { get; init; }
    public double? RetryAfter { get; init; }
}

public static class PairingCrypto
{
    private static readonly int[,] Damm = {
        {0,3,1,7,5,9,8,6,4,2}, {7,0,9,2,1,5,4,8,6,3}, {4,2,0,6,8,7,1,3,5,9},
        {1,7,5,0,9,8,3,4,2,6}, {6,1,2,3,0,4,5,9,7,8}, {3,6,7,4,2,0,9,5,8,1},
        {5,8,6,9,7,2,0,1,3,4}, {8,9,4,5,3,6,2,0,1,7}, {9,4,3,8,6,1,7,2,0,5}, {2,5,8,1,4,3,6,7,9,0}};

    public static string GenerateCode()
    {
        var code = new StringBuilder(12);
        int interim = 0;
        for (int i = 0; i < 11; i++) { int digit = RandomNumberGenerator.GetInt32(10); code.Append((char)('0' + digit)); interim = Damm[interim, digit]; }
        code.Append((char)('0' + interim));
        return code.ToString();
    }

    public static bool IsValidCode(string code)
    {
        if (code.Length != 12 || code.Any(c => !char.IsAsciiDigit(c))) return false;
        int interim = 0;
        foreach (char c in code) interim = Damm[interim, c - '0'];
        return interim == 0;
    }

    public static byte[] CodeKey(string code, ReadOnlySpan<byte> hostFingerprint)
    {
        if (code.Length != 12 || code.Any(c => !char.IsAsciiDigit(c)) || hostFingerprint.Length != 32) throw new ArgumentException("A code contains 12 ASCII digits and a fingerprint contains 32 bytes.");
        return Rfc2898DeriveBytes.Pbkdf2(Encoding.ASCII.GetBytes(code).AsSpan(), [.. Encoding.ASCII.GetBytes("sill-pair-v1"), .. hostFingerprint], 600_000, HashAlgorithmName.SHA256, 32);
    }

    public static byte[] DeviceProof(ReadOnlySpan<byte> key, ReadOnlySpan<byte> deviceFingerprint, ReadOnlySpan<byte> hostFingerprint)
        => Proof(key, "sill-pair-v1 device", deviceFingerprint, hostFingerprint);
    public static byte[] HostProof(ReadOnlySpan<byte> key, ReadOnlySpan<byte> hostFingerprint, ReadOnlySpan<byte> deviceFingerprint)
        => Proof(key, "sill-pair-v1 mac", hostFingerprint, deviceFingerprint);
    private static byte[] Proof(ReadOnlySpan<byte> key, string label, ReadOnlySpan<byte> first, ReadOnlySpan<byte> second)
    {
        if (first.Length != 32 || second.Length != 32) throw new ArgumentException("A fingerprint contains 32 bytes.");
        return HMACSHA256.HashData(key, [.. Encoding.ASCII.GetBytes(label), 0, .. first, .. second]);
    }
}

public sealed class PairingManager : IDisposable
{
    private readonly object sync = new();
    private readonly HostIdentity identity;
    private readonly string? storagePath;
    private readonly TimeProvider timeProvider;
    private Dictionary<string, PairedDevice> paired = new(StringComparer.Ordinal);
    private Window? window;
    private string closedReason = "closed";
    private bool disposed;
    public string DisplayName { get; }
    public event Action? PairingChanged;
    public event Action<string>? DeviceRemoved;
    public event Action<string>? PairingRequested;
    public Func<bool> IsHostLocked { get; set; } = () => false;

    public PairingManager(HostIdentity identity, string? stateDirectory, string displayName, TimeProvider? timeProvider = null)
    {
        this.identity = identity;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        DisplayName = CleanLabel(displayName);
        if (stateDirectory is null) return;
        storagePath = Path.Combine(stateDirectory, "paired-devices.dpapi");
        if (File.Exists(storagePath))
        {
            var raw = SecretFile.Read(storagePath);
            try
            {
                var devices = JsonSerializer.Deserialize<PairedDevice[]>(raw, NetworkJson.Options) ?? throw new CryptographicException("Invalid paired device file.");
                if (devices.Length > 128 || devices.Any(d => Base64Url.Decode(d.Fingerprint)?.Length != 32) || devices.Select(d => d.Fingerprint).Distinct(StringComparer.Ordinal).Count() != devices.Length)
                    throw new CryptographicException("Invalid paired device file.");
                paired = devices.ToDictionary(d => d.Fingerprint, StringComparer.Ordinal);
            }
            finally { CryptographicOperations.ZeroMemory(raw); }
        }
    }

    public IReadOnlyList<PairedDevice> PairedDevices { get { lock (sync) return paired.Values.OrderBy(d => d.PairedAt).ToArray(); } }
    public PairingOffer? CurrentOffer { get { lock (sync) { Expire(); return window?.Offer; } } }
    public bool IsPaired(ReadOnlySpan<byte> fingerprint) { lock (sync) return paired.ContainsKey(Base64Url.Encode(fingerprint)); }
    public PairedDevice? FindDevice(ReadOnlySpan<byte> fingerprint) { lock (sync) return paired.GetValueOrDefault(Base64Url.Encode(fingerprint)); }

    public PairingOffer OpenPairingWindow(int port = 7455, IEnumerable<System.Net.IPAddress>? localAddresses = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (IsHostLocked()) throw new InvalidOperationException("Unlock Windows before pairing a device.");
        var code = PairingCrypto.GenerateCode();
        var secret = RandomNumberGenerator.GetBytes(16);
        var codeKey = PairingCrypto.CodeKey(code, identity.Fingerprint);
        var link = "sill://pair?v=1&m=" + identity.HostId + "&k=" + Base64Url.Encode(identity.Fingerprint) + "&s=" + Base64Url.Encode(secret) + "&n=" + Uri.EscapeDataString(DisplayName) + "&p=" + port;
        if (localAddresses is not null)
            foreach (var address in localAddresses.Distinct().Take(5))
                link += "&a=" + Uri.EscapeDataString(address.ToString());
        var offer = new PairingOffer(string.Join(" ", Enumerable.Range(0, 3).Select(i => code.Substring(i * 4, 4))), link, this.timeProvider.GetUtcNow().AddMinutes(5));
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            window?.Dispose();
            window = new Window(offer, secret, codeKey, Clock());
            closedReason = "closed";
        }
        PairingChanged?.Invoke();
        return offer;
    }

    public void CancelPairingWindow()
    {
        lock (sync) { window?.Dispose(); window = null; closedReason = "closed"; }
        PairingChanged?.Invoke();
    }

    public void RemovePairedDevice(string fingerprint)
    {
        lock (sync)
        {
            if (!paired.ContainsKey(fingerprint)) return;
            var updated = new Dictionary<string, PairedDevice>(paired, StringComparer.Ordinal);
            updated.Remove(fingerprint);
            Save(updated);
            paired = updated;
        }
        DeviceRemoved?.Invoke(fingerprint);
        PairingChanged?.Invoke();
    }

    // Fingerprints are supplied by the TLS connection. Message fields never establish identity.
    public PairResult HandleRequest(PairRequest request, ReadOnlySpan<byte> deviceFingerprint, string source)
    {
        if (deviceFingerprint.Length != 32 || request.Version != 1) return Refuse("closed");
        if (request.Method == "ask")
        {
            if (IsHostLocked()) return Refuse("locked");
            bool shown;
            lock (sync) { Expire(); shown = window is not null; }
            if (!shown) PairingRequested?.Invoke(CleanLabel(request.Name));
            return Refuse(shown ? "shown" : "openOnMac");
        }
        // The Windows host requires the code or QR proof even if the device claims a cable.
        if (request.Method == "cancel") return Refuse("closed");
        PairResult result;
        bool changed = false;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Expire();
            if (window is null) return Refuse(closedReason);
            if (IsHostLocked()) return Refuse("locked");
            double now = Clock();
            double retry = Math.Max(window.NextAllowed - now, window.SourceAttempts.GetValueOrDefault(source, double.NegativeInfinity) + 5 - now);
            if (retry > 0) return new PairResult { Reason = "busy", RetryAfter = retry };
            // Bound entries independently of the network listener's admission limits.
            if (window.SourceAttempts.Count >= 128 && !window.SourceAttempts.ContainsKey(source)) return new PairResult { Reason = "busy", RetryAfter = 5 };
            window.SourceAttempts[source] = now;
            byte[]? key = request.Method switch { "qr" => window.Secret, "code" => window.CodeKey, _ => null };
            var proof = Base64Url.Decode(request.Proof);
            if (key is not null && proof is { Length: 32 } && CryptographicOperations.FixedTimeEquals(proof, PairingCrypto.DeviceProof(key, deviceFingerprint, identity.Fingerprint)))
            {
                if (paired.Count >= 128 && !paired.ContainsKey(Base64Url.Encode(deviceFingerprint))) return new PairResult { Reason = "busy", RetryAfter = 300 };
                var device = new PairedDevice(Base64Url.Encode(deviceFingerprint), CleanLabel(request.Name, "Device"), request.Model is null ? null : CleanLabel(request.Model), timeProvider.GetUtcNow().ToUnixTimeMilliseconds() / 1000.0, request.Method);
                var updated = new Dictionary<string, PairedDevice>(paired, StringComparer.Ordinal) { [device.Fingerprint] = device };
                Save(updated);
                paired = updated;
                result = new PairResult { Ok = true, HostPlatform = "windows", Proof = Base64Url.Encode(PairingCrypto.HostProof(key, identity.Fingerprint, deviceFingerprint)), MacID = identity.HostId, Name = DisplayName, RecognitionKey = identity.RecognitionKey };
                window.Dispose(); window = null; closedReason = "closed"; changed = true;
            }
            else
            {
                window.Failures++;
                if (window.Failures >= 5) { window.Dispose(); window = null; closedReason = "closed"; result = Refuse("stopped"); changed = true; }
                else { window.NextAllowed = now + (1 << (window.Failures - 1)); result = new PairResult { Reason = "code", TriesLeft = 5 - window.Failures }; }
            }
        }
        if (changed) PairingChanged?.Invoke();
        return result;
    }

    private void Save(Dictionary<string, PairedDevice> devices)
    {
        if (storagePath is not null) SecretFile.Write(storagePath, JsonSerializer.SerializeToUtf8Bytes(devices.Values.ToArray(), NetworkJson.Options));
    }
    private void Expire()
    {
        if (window is not null && Clock() - window.Started >= 300) { window.Dispose(); window = null; closedReason = "expired"; }
    }
    private double Clock() => timeProvider.GetTimestamp() / (double)timeProvider.TimestampFrequency;
    private static PairResult Refuse(string reason) => new() { Reason = reason };
    public static string CleanLabel(string? value, string fallback = "")
    {
        var result = new StringBuilder();
        foreach (var rune in (value ?? "").EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator) continue;
            result.Append(rune.ToString());
            if (result.Length >= 64) break;
        }
        var label = result.ToString().Trim();
        return label.Length == 0 ? fallback : label;
    }
    public void Dispose() { lock (sync) { disposed = true; window?.Dispose(); window = null; } }

    private sealed class Window(PairingOffer offer, byte[] secret, byte[] codeKey, double started) : IDisposable
    {
        public PairingOffer Offer { get; } = offer;
        public byte[] Secret { get; } = secret;
        public byte[] CodeKey { get; } = codeKey;
        public double Started { get; } = started;
        public int Failures { get; set; }
        public double NextAllowed { get; set; }
        public Dictionary<string, double> SourceAttempts { get; } = new(StringComparer.Ordinal);
        public void Dispose() { CryptographicOperations.ZeroMemory(Secret); CryptographicOperations.ZeroMemory(CodeKey); }
    }
}

internal static class NetworkJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, MaxDepth = 16 };
}
