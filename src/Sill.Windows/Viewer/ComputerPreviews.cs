using System.Security.Cryptography;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;

namespace Sill.Windows.Viewer;

// Only the paired host's identity can retrieve a picture. Discovery names and
// addresses can change or be reused by another computer.
internal sealed record ComputerPreview(string Device, DateTimeOffset Captured, int Width, int Height, byte[] Bgra)
{
    internal const int MaxWidth = 256, MaxHeight = 144;
    internal bool Available(DateTimeOffset now) => Device is { Length: > 0 and <= 128 } &&
        Width is > 0 and <= MaxWidth && Height is > 0 and <= MaxHeight && Bgra?.Length == Width * Height * 4 &&
        Captured <= now && now - Captured < TimeSpan.FromHours(24);
}

internal sealed class ComputerPreviews
{
    private const int Limit = 8;
    private readonly string? path;
    private readonly TimeProvider clock;
    private readonly List<ComputerPreview> entries = [];
    internal int Revision { get; private set; }

    internal ComputerPreviews(string? directory, IReadOnlyCollection<string> paired, TimeProvider? clock = null)
    {
        this.clock = clock ?? TimeProvider.System;
        if (directory is null) return;
        path = Path.Combine(directory, "computer-previews.dpapi");
        try
        {
            if (!File.Exists(path)) return;
            if (new FileInfo(path).Length > 2 * 1024 * 1024) { File.Delete(path); return; }
            var stored = Wire.Decode<ComputerPreview[]>(SecretFile.Read(path));
            var now = this.clock.GetUtcNow();
            if (stored is not null)
                entries.AddRange(stored.Where(p => p is not null && p.Available(now) && paired.Contains(p.Device))
                    .DistinctBy(p => p.Device).Take(Limit));
            if (entries.Count != stored?.Length) Save();
        }
        catch (CryptographicException) { Save(); }
        catch (Exception error) when (StorageFailure(error)) { }
    }

    internal ComputerPreview? Find(string? device)
    {
        var now = clock.GetUtcNow();
        return device is null ? null : entries.FirstOrDefault(p => p.Device == device && p.Available(now));
    }

    internal void Remember(ComputerPreview preview)
    {
        var now = clock.GetUtcNow();
        if (!preview.Available(now)) return;
        entries.RemoveAll(p => p.Device == preview.Device || !p.Available(now));
        entries.Insert(0, preview);
        if (entries.Count > Limit) entries.RemoveRange(Limit, entries.Count - Limit);
        Save();
    }

    internal void Remove(string? device)
    {
        if (device is not null && entries.RemoveAll(p => p.Device == device) != 0) Save();
    }

    internal void Expire()
    {
        var now = clock.GetUtcNow();
        if (entries.RemoveAll(p => !p.Available(now)) != 0) Save();
    }

    private void Save()
    {
        Revision++;
        if (path is null) return;
        try
        {
            if (entries.Count == 0) File.Delete(path);
            else SecretFile.Write(path, Wire.Encode(entries));
        }
        catch (Exception error) when (StorageFailure(error))
        {
            // A stale file must not restore a picture removed for privacy.
            try { File.Delete(path); }
            catch (Exception removal) when (StorageFailure(removal)) { }
        }
    }

    private static bool StorageFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or CryptographicException or System.Security.SecurityException;
}
