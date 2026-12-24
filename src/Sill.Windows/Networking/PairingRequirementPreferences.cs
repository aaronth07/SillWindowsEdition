using System.Security.Cryptography;
using System.Text.Json;

namespace Sill.Windows.Networking;

internal sealed class PairingRequirementPreferences
{
    private readonly string? path;
    internal bool Required { get; private set; } = true;
    internal string? Error { get; private set; }

    internal PairingRequirementPreferences(string? directory)
    {
        path = directory is null ? null : Path.Combine(directory, "pairing-requirement.dpapi");
        if (path is null || !File.Exists(path)) return;
        try
        {
            if (new FileInfo(path).Length > 4096) throw new InvalidDataException();
            Required = JsonSerializer.Deserialize<bool>(SecretFile.Read(path));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        { Error = "Pairing settings could not be read. Pairing is required."; }
    }

    internal void Save(bool required)
    {
        if (path is not null) SecretFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(required));
        Required = required;
        Error = null;
    }

    internal void RequireForSession() => Required = true;
}
