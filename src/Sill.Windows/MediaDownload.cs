using System.IO.Compression;
using System.Security.Cryptography;
using Sill.Windows.Video;

namespace Sill.Windows;

internal static class MediaDownload
{
    private const string ArchiveName = "ffmpeg-9.1-essentials_build";
    private const string ArchiveHash = "b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd";
    private const long ArchiveSize = 119_467_219;
    private const long ExecutableSize = 110_590_976;
    private static readonly HttpClient Client = new();
    private static readonly Uri ArchiveUri = new($"https://github.com/GyanD/codexffmpeg/releases/download/9.1/{ArchiveName}.zip");

    internal static Task<string> InstallAsync(string stateDirectory, CancellationToken cancellationToken) =>
        InstallAsync(stateDirectory, Client, ArchiveUri, cancellationToken);

    internal static async Task<string> InstallAsync(string stateDirectory, HttpClient client, Uri uri, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var ct = deadline.Token;
        string destination = Path.Combine(stateDirectory, "tools", "ffmpeg-9.1", "ffmpeg.exe");
        string directory = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        try
        {
            string archive = Path.Combine(temporary, "download.zip");
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long length && length != ArchiveSize)
                throw new InvalidDataException("The FFmpeg download has an unexpected size.");
            await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var file = File.Create(archive))
            {
                byte[] buffer = new byte[128 * 1024];
                long total = 0;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                for (int count; (count = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0;)
                {
                    total += count;
                    if (total > ArchiveSize) throw new InvalidDataException("The FFmpeg download exceeds the expected size.");
                    hash.AppendData(buffer, 0, count);
                    await file.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                }
                if (total != ArchiveSize || !hash.GetHashAndReset().AsSpan().SequenceEqual(Convert.FromHexString(ArchiveHash)))
                    throw new InvalidDataException("The FFmpeg download did not match its published checksum.");
            }
            string executable = Path.Combine(temporary, "ffmpeg.exe");
            using (var zip = ZipFile.OpenRead(archive))
            {
                var entry = zip.GetEntry($"{ArchiveName}/bin/ffmpeg.exe");
                if (entry?.Length != ExecutableSize) throw new InvalidDataException("The FFmpeg executable was missing from the download.");
                await using var source = entry.Open();
                await using var target = File.Create(executable);
                await source.CopyToAsync(target, ct).ConfigureAwait(false);
            }
            var probe = await FfmpegVideoSource.ProbeAsync(executable, ct).ConfigureAwait(false);
            if (!probe.Available) throw new InvalidDataException(probe.Diagnostic);
            ct.ThrowIfCancellationRequested();
            try { File.Move(executable, destination, overwrite: true); }
            catch (IOException) when (File.Exists(destination))
            {
                // A second instance may have already completed provisioning.
                if (!(await FfmpegVideoSource.ProbeAsync(destination, ct).ConfigureAwait(false)).Available) throw;
            }
            return destination;
        }
        finally { Directory.Delete(temporary, recursive: true); }
    }
}
