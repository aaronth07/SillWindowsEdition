using System.Collections.Concurrent;
using Sill.Windows.Protocol;

namespace Sill.Windows.Video;

internal sealed record VideoFormatSupport(bool Hevc10, bool Hevc444, bool Av1)
{
    internal byte? SupportedFormatMask { get; init; }
    internal bool Supports(NegotiatedVideo format) => SupportedFormatMask is { } mask ? (mask & format.Bit) != 0 :
        (format.Codec == VideoCodec.Hevc || Av1) && (format.BitDepth == 8 || Hevc10) && (!format.Chroma444 || Hevc444);
    // Probe synthetic formats through the configured encoder and decoder. Driver and display
    // capabilities are checked separately when a stream starts or HDR presentation is requested.
    private static readonly ConcurrentDictionary<(string Path, long Size, long Modified), Task<VideoFormatSupport>> cache = new();
    private static readonly ConcurrentDictionary<(string Path, long Size, long Modified), Task<VideoFormatSupport>> decoderCache = new();

    internal VideoPeerCapabilities ToPeer(string preferredCodec = "auto", int preferredBitDepth = 8, bool prefer444 = false) =>
        new(Codecs: Av1 ? ["hevc", "av1"] : ["hevc"], BitDepths: Hevc10 ? [8, 10] : [8], Chroma444: Hevc444,
            PreferredCodec: preferredCodec is "auto" or "hevc" or "av1" ? preferredCodec : "auto",
            PreferredBitDepth: preferredBitDepth == 10 ? 10 : 8, PreferChroma444: prefer444, SupportedFormatMask: SupportedFormatMask);

    internal static async Task<VideoFormatSupport> ProbeAsync(string ffmpeg, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var file = new FileInfo(ffmpeg);
        if (!file.Exists) return new(false, false, false);
        var task = cache.GetOrAdd((file.FullName, file.Length, file.LastWriteTimeUtc.Ticks), key => ProbeCoreAsync(key.Path));
        return await task.WaitAsync(ct).ConfigureAwait(false);
    }

    internal static async Task<VideoFormatSupport> ProbeDecoderAsync(string ffmpeg, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var file = new FileInfo(ffmpeg);
        if (!file.Exists) return new(false, false, false);
        var task = decoderCache.GetOrAdd((file.FullName, file.Length, file.LastWriteTimeUtc.Ticks), key => ProbeDecoderCoreAsync(key.Path));
        return await task.WaitAsync(ct).ConfigureAwait(false);
    }

    private static async Task<VideoFormatSupport> ProbeDecoderCoreAsync(string ffmpeg)
    {
        var directory = Directory.CreateTempSubdirectory("sill-decoder-formats-");
        try
        {
            var fixtures = new[] { "hevc-10-420", "hevc-8-444", "hevc-10-444", "av1-8-420", "av1-10-420", "av1-8-444", "av1-10-444" };
            // Two decoder processes at a time bound the work on small clients.
            using var concurrency = new SemaphoreSlim(2);
            var checks = fixtures.Select(async name =>
            {
                await concurrency.WaitAsync().ConfigureAwait(false);
                try
                {
                    string sample = Path.Combine(directory.FullName, name + ".bin");
                    using var resource = typeof(VideoFormatSupport).Assembly.GetManifestResourceStream("Sill.Windows.VideoProbes." + name + ".bin")
                        ?? throw new InvalidDataException("A video decoder test fixture is missing.");
                    await using (var file = File.Create(sample)) await resource.CopyToAsync(file).ConfigureAwait(false);
                    string output = Path.Combine(directory.FullName, name + ".bmp");
                    var decoded = await FfmpegVideoSource.RunDiagnosticAsync(ffmpeg,
                        ["-hide_banner", "-loglevel", "error", "-xerror", "-hwaccel", "none", "-f", name.StartsWith("hevc", StringComparison.Ordinal) ? "hevc" : "ivf",
                            "-i", sample, "-frames:v", "1", "-pix_fmt", "bgra", output], CancellationToken.None).ConfigureAwait(false);
                    return decoded.ExitCode == 0 && File.Exists(output) && new FileInfo(output).Length == 64 * 64 * 4 + 54;
                }
                catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or OperationCanceledException) { return false; }
                finally { concurrency.Release(); }
            }).ToArray();
            bool[] passed = await Task.WhenAll(checks).ConfigureAwait(false);
            return FromChecks(passed);
        }
        finally { directory.Delete(true); }
    }

    private static async Task<VideoFormatSupport> ProbeCoreAsync(string ffmpeg)
    {
        var directory = Directory.CreateTempSubdirectory("sill-video-formats-");
        try
        {
            return await ProbeEncoderFormatsAsync(CheckAsync).ConfigureAwait(false);

            async Task<bool> CheckAsync(string encoder, string pixels, string profile, string format)
            {
                string sample = Path.Combine(directory.FullName, "sample." + format);
                File.Delete(sample);
                var args = new List<string> { "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=size=64x64:rate=1",
                    "-frames:v", "1", "-c:v", encoder, "-threads", "2" };
                args.AddRange(encoder == "libx265" ? ["-preset", "ultrafast", "-x265-params", "pools=1:frame-threads=1:log-level=error"] :
                    new[] { "-usage", "realtime", "-cpu-used", "8", "-lag-in-frames", "0" });
                args.AddRange(["-vf", "scale", "-pix_fmt", "+" + pixels, "-profile:v", profile, "-f", format, sample]);
                var encoded = await FfmpegVideoSource.RunDiagnosticAsync(ffmpeg, args.ToArray(), CancellationToken.None).ConfigureAwait(false);
                if (encoded.ExitCode != 0 || !File.Exists(sample) || new FileInfo(sample).Length == 0) return false;
                string decoded = Path.Combine(directory.FullName, "frame.bmp");
                File.Delete(decoded);
                var result = await FfmpegVideoSource.RunDiagnosticAsync(ffmpeg,
                    ["-hide_banner", "-loglevel", "error", "-xerror", "-f", format, "-i", sample, "-frames:v", "1", "-pix_fmt", "bgra", decoded], CancellationToken.None).ConfigureAwait(false);
                return result.ExitCode == 0 && File.Exists(decoded) && new FileInfo(decoded).Length > 54;
            }
        }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            return new(false, false, false);
        }
        finally { directory.Delete(true); }
    }

    internal static async Task<VideoFormatSupport> ProbeEncoderFormatsAsync(Func<string, string, string, string, Task<bool>> check)
    {
        bool hevc10 = await check("libx265", "yuv420p10le", "main10", "hevc").ConfigureAwait(false);
        bool hevc444 = await check("libx265", "yuv444p", "main444-8", "hevc").ConfigureAwait(false);
        bool hevcFull10 = await check("libx265", "yuv444p10le", "main444-10", "hevc").ConfigureAwait(false);
        bool av1 = await check("libaom-av1", "yuv420p", "0", "ivf").ConfigureAwait(false);
        bool av1Ten = await check("libaom-av1", "yuv420p10le", "0", "ivf").ConfigureAwait(false);
        bool av1Full = await check("libaom-av1", "yuv444p", "1", "ivf").ConfigureAwait(false);
        bool av1Full10 = await check("libaom-av1", "yuv444p10le", "1", "ivf").ConfigureAwait(false);
        return FromChecks([hevc10, hevc444, hevcFull10, av1, av1Ten, av1Full, av1Full10]);
    }

    private static VideoFormatSupport FromChecks(bool[] passed)
    {
        byte mask = 1;
        for (int i = 0; i < passed.Length; i++)
            if (passed[i]) mask |= (byte)(2 << i);
        // Older Windows peers combine all advertised flags. Keep that subset usable.
        bool ten = passed[0], chroma = passed[1] && (!ten || passed[2]);
        bool av1 = passed[3] && (!ten || passed[4]) && (!chroma || passed[5] && (!ten || passed[6]));
        return new(ten, chroma, av1) { SupportedFormatMask = mask };
    }
}
