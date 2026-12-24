using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace Sill.Windows.Networking;

public sealed class HostIdentity : IDisposable
{
    private readonly ECDsa key;
    private long infoIssuedAt;
    private readonly byte[] recognitionKey;
    private readonly byte[] fingerprint;
    public X509Certificate2 Certificate { get; }
    public byte[] Fingerprint => fingerprint.ToArray();
    public string HostId { get; }

    private HostIdentity(byte[] privateKey, byte[] recognitionKey)
    {
        if (recognitionKey.Length != 32) throw new CryptographicException("Invalid recognition key.");
        key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(privateKey, out var consumed);
        if (consumed != privateKey.Length || key.KeySize != 256 || key.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7")
            throw new CryptographicException("A P-256 identity is required.");
        this.recognitionKey = recognitionKey.ToArray();
        fingerprint = SHA256.HashData(key.ExportSubjectPublicKeyInfo());
        HostId = MakeHostId(fingerprint);
        var request = new CertificateRequest("CN=" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)), key, HashAlgorithmName.SHA256);
        using var generated = request.CreateSelfSigned(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(9999, 12, 31, 0, 0, 0, TimeSpan.Zero));
        if (OperatingSystem.IsWindows())
        {
            // Schannel requires a user key container. Omitting PersistKeySet makes certificate
            // disposal delete this temporary Windows-protected key; reusable state uses DPAPI.
            var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var pfx = generated.Export(X509ContentType.Pkcs12, password);
            try { Certificate = X509CertificateLoader.LoadPkcs12(pfx, password, X509KeyStorageFlags.UserKeySet); }
            finally { CryptographicOperations.ZeroMemory(pfx); }
        }
        else Certificate = new X509Certificate2(generated);
    }

    public static HostIdentity CreateEphemeral()
    {
        using var generated = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var raw = generated.ExportPkcs8PrivateKey();
        try { return new HostIdentity(raw, RandomNumberGenerator.GetBytes(32)); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    public static HostIdentity LoadOrCreate(string stateDirectory)
    {
        var path = Path.Combine(stateDirectory, "identity.dpapi");
        if (File.Exists(path))
        {
            var raw = SecretFile.Read(path);
            try
            {
                var saved = JsonSerializer.Deserialize<StoredIdentity>(raw) ?? throw new CryptographicException("Invalid identity file.");
                var privateKey = Convert.FromBase64String(saved.PrivateKey);
                try { return new HostIdentity(privateKey, Convert.FromBase64String(saved.RecognitionKey)); }
                finally { CryptographicOperations.ZeroMemory(privateKey); }
            }
            finally { CryptographicOperations.ZeroMemory(raw); }
        }
        var identity = CreateEphemeral();
        var keyBytes = identity.key.ExportPkcs8PrivateKey();
        var encoded = JsonSerializer.SerializeToUtf8Bytes(new StoredIdentity(Convert.ToBase64String(keyBytes), Convert.ToBase64String(identity.recognitionKey)));
        try { SecretFile.Write(path, encoded, overwrite: false); }
        catch { identity.Dispose(); throw; }
        finally { CryptographicOperations.ZeroMemory(keyBytes); CryptographicOperations.ZeroMemory(encoded); }
        return identity;
    }

    public string RecognitionKey => Base64Url.Encode(recognitionKey);

    public string CreateRecognitionTag()
    {
        var nonce = RandomNumberGenerator.GetBytes(6);
        var mac = HMACSHA256.HashData(recognitionKey.AsSpan(), [.. Encoding.ASCII.GetBytes("sill-tag-v1"), .. nonce]);
        return Base64Url.Encode([.. nonce, .. mac.AsSpan(0, 6)]);
    }

    public byte[] CreateSignedHostInfo(string name, int port, RemoteAccessSettings? remote = null)
    {
        lock (key)
        {
            remote ??= new();
            infoIssuedAt = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), infoIssuedAt + 1);
            var info = JsonSerializer.SerializeToUtf8Bytes(new { v = 1, macID = HostId, name = PairingManager.CleanLabel(name), issuedAt = infoIssuedAt / 1000.0, remoteAccess = remote.Enabled, remotePort = port, internet = remote.Enabled && remote.Internet, addresses = remote.Addresses.Select(a => new { host = a.Host, port = a.Port, kind = a.Kind, via = a.Via }) });
            var parameters = key.ExportParameters(false);
            var point = new byte[] { 4 }.Concat(parameters.Q.X!).Concat(parameters.Q.Y!).ToArray();
            var signature = key.SignData(info, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            return JsonSerializer.SerializeToUtf8Bytes(new { info = Convert.ToBase64String(info), key = Convert.ToBase64String(point), sig = Convert.ToBase64String(signature) });
        }
    }

    public static byte[]? GetFingerprint(X509Certificate? certificate)
    {
        if (certificate is null) return null;
        using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        using var publicKey = leaf.GetECDsaPublicKey();
        if (publicKey is null || publicKey.KeySize != 256 || publicKey.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7") return null;
        return SHA256.HashData(publicKey.ExportSubjectPublicKeyInfo());
    }

    public static string MakeHostId(ReadOnlySpan<byte> fingerprint)
    {
        if (fingerprint.Length != 32) throw new ArgumentException("A fingerprint contains 32 bytes.", nameof(fingerprint));
        const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        var result = new StringBuilder(16);
        int buffer = 0, bits = 0;
        foreach (var value in fingerprint[..10])
        {
            buffer = (buffer << 8) | value; bits += 8;
            while (bits >= 5) { bits -= 5; result.Append(alphabet[(buffer >> bits) & 31]); }
            buffer &= (1 << bits) - 1;
        }
        return result.ToString();
    }

    public void Dispose() { Certificate.Dispose(); key.Dispose(); CryptographicOperations.ZeroMemory(recognitionKey); }
    private sealed record StoredIdentity(string PrivateKey, string RecognitionKey);
}

public static class Base64Url
{
    public static string Encode(ReadOnlySpan<byte> bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    public static byte[]? Decode(string? text)
    {
        if (text is null || text.Length % 4 == 1 || text.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))) return null;
        try
        {
            var decoded = Convert.FromBase64String(text.Replace('-', '+').Replace('_', '/') + new string('=', (4 - text.Length % 4) % 4));
            return Encode(decoded) == text ? decoded : null;
        }
        catch (FormatException) { return null; }
    }
}

internal static class SecretFile
{
    public static byte[] Read(string path) => Transform(File.ReadAllBytes(path), protect: false);
    public static void Write(string path, byte[] value, bool overwrite = true)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var protectedBytes = Transform(value, protect: true);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            { stream.Write(protectedBytes); stream.Flush(flushToDisk: true); }
            File.Move(temporary, path, overwrite);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static unsafe byte[] Transform(byte[] value, bool protect)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Persistent identity storage requires Windows DPAPI.");
        var input = new DataBlob { Length = value.Length, Data = Marshal.AllocHGlobal(value.Length) };
        try
        {
            Marshal.Copy(value, 0, input.Data, value.Length);
            DataBlob output;
            var ok = protect ? CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output)
                             : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!ok) throw new CryptographicException("Windows could not protect or read the saved identity.", new Win32Exception(Marshal.GetLastWin32Error()));
            try { var result = new byte[output.Length]; Marshal.Copy(output.Data, result, 0, result.Length); return result; }
            finally
            {
                CryptographicOperations.ZeroMemory(new Span<byte>((void*)output.Data, output.Length));
                LocalFree(output.Data);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(new Span<byte>((void*)input.Data, input.Length));
            Marshal.FreeHGlobal(input.Data);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct DataBlob { public int Length; public IntPtr Data; }
    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);
    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr data);
}
