using System.Diagnostics;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Sill.Windows.Video;

/// <summary>SDR and Main 10 HLG HEVC streaming using an explicitly configured FFmpeg executable.</summary>
public sealed class FfmpegVideoSource : IAsyncDisposable
{
    public const string MinimumFfmpegVersion = "7.1";
    private readonly string ffmpegPath;
    private readonly CaptureTarget target;
    private readonly VideoProfile profile;
    private readonly bool tryHardware;
    private readonly byte[]? generatedFrame;
    private bool UsesRawInput => target.Kind != CaptureTargetKind.Synthetic || generatedFrame is not null;
    private static readonly ConcurrentDictionary<(string Tool, VideoDynamicRange Range, VideoCodec Codec, int Depth, bool Chroma), (string Name, long At)> recentEncoders = new();
    private volatile string activeEncoder = "";
    internal string ActiveEncoder => activeEncoder;
    private WindowPreview? preview;
    internal sealed record WindowPreview(byte[] Pixels, int Width, int Height);
    internal WindowPreview? TakePreview() => Interlocked.Exchange(ref preview, null);
    private readonly object gate = new();
    private readonly CancellationTokenSource disposed = new();
    private CancellationTokenSource? generation;
    private bool running;
    private long restartRequested;
    private double timestampOriginWall;
    private long timestampOriginClock;

    public FfmpegVideoSource(string ffmpegPath, CaptureTarget target, VideoProfile profile, bool tryHardware = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ffmpegPath);
        profile.Validate();
        if (!Enum.IsDefined(target.Kind)) throw new ArgumentOutOfRangeException(nameof(target));
        if (target.Kind != CaptureTargetKind.Synthetic && !OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Desktop capture requires Windows.");
        if (target.Kind != CaptureTargetKind.Synthetic && target.NativeId == 0) throw new ArgumentException("Choose a window or monitor before capture.", nameof(target));
        this.ffmpegPath = ffmpegPath;
        this.target = target;
        this.profile = profile;
        this.tryHardware = tryHardware;
    }

    internal const int GeneratedFrameMaxFps = 30;

    // Bounded fixture injection exercises the raw capture input without reading a desktop.
    // Public capture sources never select this constructor.
    internal FfmpegVideoSource(string ffmpegPath, CaptureTarget target, VideoProfile profile, byte[] generatedFrame)
        : this(ffmpegPath, target, profile)
    {
        ArgumentNullException.ThrowIfNull(generatedFrame);
        if (target.Kind != CaptureTargetKind.Synthetic || profile.Width > 640 || profile.Height > 360 || profile.Fps > GeneratedFrameMaxFps ||
            generatedFrame.Length != checked(profile.Width * profile.Height * (profile.EffectiveBitDepth == 10 ? 8 : 4)))
            throw new ArgumentException("Generated capture fixtures require bounded raw frames.", nameof(generatedFrame));
        this.generatedFrame = (byte[])generatedFrame.Clone();
    }

    public void RequestKeyframe()
    {
        lock (gate)
        {
            // Startup already produces a keyframe. Restarting here can starve a slow capture worker.
            if (activeEncoder.Length == 0) return;
            Interlocked.Increment(ref restartRequested);
            generation?.Cancel();
        }
    }

    public async Task RunAsync(Func<EncodedVideoFrame, CancellationToken, ValueTask> onFrame, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onFrame);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed.IsCancellationRequested, this);
            if (running) throw new InvalidOperationException("The video source is already running.");
            running = true;
            timestampOriginWall = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
            timestampOriginClock = Stopwatch.GetTimestamp();
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, disposed.Token);
        recentEncoders.TryGetValue(EncoderCacheKey, out var last);
        var candidates = EncoderCandidates(profile.Codec, tryHardware, last.Name, Environment.TickCount64 - last.At);
        int candidate = 0;
        try
        {
            while (true)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                long observed;
                CancellationTokenSource current;
                lock (gate)
                {
                    observed = Interlocked.Read(ref restartRequested);
                    activeEncoder = "";
                    current = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    generation = current;
                }
                string codec = candidates[candidate];
                try
                {
                    await RunGenerationAsync(codec, (frame, token) =>
                    {
                        if (activeEncoder != codec)
                        {
                            if (frame.ParameterSets is not { } sets || !frame.IsKeyframe) return ValueTask.CompletedTask;
                            var config = profile.Codec == VideoCodec.Hevc ? Viewer.HevcConfiguration.Parse(sets) : null;
                            if (profile.Codec == VideoCodec.Av1 ? !Av1Ivf.IsConfiguration(sets) :
                                config is null || config.UnsupportedHdr || config.BitDepth != profile.EffectiveBitDepth || config.Chroma444 != profile.Chroma444 ||
                                (config.Hlg != null) != (profile.DynamicRange == VideoDynamicRange.Hlg))
                                throw new InvalidDataException("Encoder output did not match the negotiated video format.");
                            activeEncoder = codec;
                            // Reusing a fallback must not extend its retry deadline indefinitely.
                            if (tryHardware && (candidate != 0 || last.Name != codec))
                                recentEncoders[EncoderCacheKey] = (codec, Environment.TickCount64);
                        }
                        return onFrame(frame, token);
                    }, current.Token);
                }
                catch (Exception error) when (!current.IsCancellationRequested && candidate + 1 < candidates.Length &&
                    error is IOException or InvalidDataException)
                {
                    activeEncoder = "";
                    candidate++;
                    continue;
                }
                catch (OperationCanceledException) when (!lifetime.IsCancellationRequested && observed != Interlocked.Read(ref restartRequested)) { }
                finally
                {
                    lock (gate) { generation = null; current.Dispose(); }
                }
                if (observed == Interlocked.Read(ref restartRequested)) throw new IOException("The video encoder stopped unexpectedly.");
            }
        }
        finally { lock (gate) running = false; }
    }

    private (string, VideoDynamicRange, VideoCodec, int, bool) EncoderCacheKey =>
        (ffmpegPath, profile.DynamicRange, profile.Codec, profile.EffectiveBitDepth, profile.Chroma444);

    internal static string[] EncoderCandidates(VideoCodec codec, bool hardware, string? previous, long ageMs)
    {
        bool av1 = codec == VideoCodec.Av1;
        string software = av1 ? "libaom-av1" : "libx265";
        if (!hardware) return [software];
        string[] names = av1 ? ["av1_nvenc", "av1_qsv", "av1_amf", software] :
            ["hevc_nvenc", "hevc_qsv", "hevc_amf", software];
        // Avoid starting three failing encoder and capture processes on every resize.
        // Retry hardware on a later stream start, without interrupting an active picture.
        int index = Array.IndexOf(names, previous);
        if (index > 0 && ageMs >= 0 && ageMs < (previous == software ? 15_000 : 300_000))
        {
            Array.Copy(names, 0, names, 1, index);
            names[0] = previous!;
        }
        return names;
    }

    internal static void ResetEncoderPreference(string ffmpegPath)
    {
        foreach (var key in recentEncoders.Keys)
            if (key.Tool == ffmpegPath) recentEncoders.TryRemove(key, out _);
    }

    public static async Task<VideoCapabilities> ProbeAsync(string ffmpegPath, CancellationToken token = default)
    {
        try
        {
            var versionResult = await RunDiagnosticAsync(ffmpegPath, ["-version"], token);
            var match = Regex.Match(versionResult.Output, @"ffmpeg version (?:n)?(\d+)\.(\d+)", RegexOptions.CultureInvariant);
            if (versionResult.ExitCode != 0 || !match.Success) return new(false, "unknown", false, "FFmpeg did not report a supported release version. Install FFmpeg 7.1 or later.");
            var version = new Version(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture));
            if (version < new Version(7, 1)) return new(false, version.ToString(), false, "FFmpeg 7.1 or later is required.");
            var directory = Directory.CreateTempSubdirectory("sill-media-probe-");
            try
            {
                string sample = Path.Combine(directory.FullName, "sample.hevc");
                var encoder = await RunDiagnosticAsync(ffmpegPath,
                    ["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=size=64x64:rate=1", "-frames:v", "1",
                        "-c:v", "libx265", "-preset", "ultrafast", "-x265-params", "pools=1:frame-threads=1:log-level=error",
                        "-pix_fmt", "yuv420p", "-f", "hevc", sample], token);
                if (encoder.ExitCode != 0 || !File.Exists(sample))
                    return new(false, version.ToString(), false, "FFmpeg could not initialize the libx265 HEVC encoder.");
                var viewer = await RunDiagnosticAsync(ffmpegPath,
                    ["-hide_banner", "-loglevel", "error", "-xerror", "-f", "hevc", "-i", sample, "-frames:v", "1",
                        "-c:v", "bmp", "-pix_fmt", "bgra", "-f", "image2pipe", Path.Combine(directory.FullName, "frame.bmp")], token);
                return viewer.ExitCode == 0
                    ? new(true, version.ToString(), true, "HEVC encoding and viewer decoding are available.")
                    : new(false, version.ToString(), true, "FFmpeg could not decode HEVC and produce BGRA viewer frames.");
            }
            finally { directory.Delete(recursive: true); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            return new(false, "unknown", false, "FFmpeg could not be started or its capability check timed out. Configure a working FFmpeg 7.1 or later executable.");
        }
    }

    private async Task RunGenerationAsync(string codec, Func<EncodedVideoFrame, CancellationToken, ValueTask> onFrame, CancellationToken token)
    {
        using var children = new ChildProcessJob();
        using var encoder = new Process { StartInfo = BuildEncoderStartInfo(codec) };
        Process? capture = null;
        Task? pump = null;
        Task<string>? captureErrors = null;
        Task<string>? encoderErrors = null;
        try
        {
            token.ThrowIfCancellationRequested();
            encoder.Start();
            children.Add(encoder);
            using var stopEncoder = token.Register(() => Kill(encoder));
            encoderErrors = ReadBoundedAsync(encoder.StandardError, token);
            if (generatedFrame is not null)
                pump = PumpGeneratedAsync(encoder.StandardInput.BaseStream, token);
            else if (target.Kind != CaptureTargetKind.Synthetic)
            {
                capture = new Process { StartInfo = GdiCaptureWorker.CreateStartInfo(target, profile) };
                capture.Start();
                children.Add(capture);
                captureErrors = ReadBoundedAsync(capture.StandardError, token);
                pump = PumpAsync(capture.StandardOutput.BaseStream, encoder.StandardInput.BaseStream, token);
            }
            using var stopCapture = token.Register(() => { if (capture != null) Kill(capture); });
            if (profile.Codec == VideoCodec.Av1)
            {
                await Av1Ivf.ReadAsync(encoder.StandardOutput.BaseStream, onFrame,
                    () => timestampOriginWall + Stopwatch.GetElapsedTime(timestampOriginClock).TotalSeconds, profile, token).ConfigureAwait(false);
                return;
            }
            var parser = new HevcAnnexBReader();
            var buffer = new byte[64 * 1024];
            var frames = new List<EncodedVideoFrame>();
            void Emit(byte[] bytes, bool key, byte[]? parameters) => frames.Add(new(bytes, key, timestampOriginWall + Stopwatch.GetElapsedTime(timestampOriginClock).TotalSeconds, parameters));
            while (true)
            {
                int read;
                try { read = await encoder.StandardOutput.BaseStream.ReadAsync(buffer, token).AsTask().WaitAsync(TimeSpan.FromSeconds(10), token); }
                catch (TimeoutException) { throw new IOException("The video encoder produced no output for ten seconds."); }
                token.ThrowIfCancellationRequested();
                if (read == 0) break;
                parser.Append(buffer.AsSpan(0, read), Emit);
                foreach (var frame in frames) await onFrame(frame, token);
                frames.Clear();
            }
            token.ThrowIfCancellationRequested();
            parser.Complete(Emit);
            foreach (var frame in frames) await onFrame(frame, token);
            throw new IOException("The video capture or HEVC encoder exited unexpectedly. Verify the selected source and FFmpeg configuration.");
        }
        catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        finally
        {
            if (capture != null) Kill(capture);
            Kill(encoder);
            if (pump != null) await ObserveAsync(pump);
            if (captureErrors != null) await ObserveAsync(captureErrors);
            if (encoderErrors != null) await ObserveAsync(encoderErrors);
            if (capture != null) { await ReapAsync(capture); capture.Dispose(); }
            await ReapAsync(encoder);
        }
    }

    internal ProcessStartInfo BuildEncoderStartInfo(string codec = "libx265")
    {
        var info = MakeProcessInfo(ffmpegPath);
        info.RedirectStandardInput = UsesRawInput;
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-threads", "2" };
        var size = $"{profile.Width}x{profile.Height}";
        var fps = profile.Fps.ToString(CultureInfo.InvariantCulture);
        bool hdr = profile.DynamicRange == VideoDynamicRange.Hlg;
        bool tenBit = profile.EffectiveBitDepth == 10;
        bool av1 = profile.Codec == VideoCodec.Av1;
        if (!UsesRawInput) args.AddRange(["-re", "-f", "lavfi", "-i", $"testsrc2=size={size}:rate={fps}"]);
        else args.AddRange(["-probesize", "32", "-analyzeduration", "0", "-f", "rawvideo", "-pixel_format", tenBit ? "rgba64le" : "bgra", "-video_size", size, "-framerate", fps, "-i", "pipe:0"]);
        var range = UsesRawInput ? "pc" : "tv";
        string preset = profile.PrioritizeSpeed ? "ultrafast" : "superfast";
        string matrix = hdr ? "bt2020" : "bt709";
        args.AddRange(["-an", "-c:v", codec]);
        args.AddRange(codec switch
        {
            "hevc_nvenc" or "av1_nvenc" => ["-preset", profile.PrioritizeSpeed ? "p2" : "p4", "-tune", "ull", "-zerolatency", "1", "-delay", "0"],
            "hevc_qsv" or "av1_qsv" => ["-preset", profile.PrioritizeSpeed ? "veryfast" : "medium", "-async_depth", "1"],
            "hevc_amf" or "av1_amf" => ["-usage", "ultralowlatency", "-quality", profile.PrioritizeSpeed ? "speed" : "balanced"],
            "libaom-av1" => ["-usage", "realtime", "-cpu-used", profile.PrioritizeSpeed ? "8" : "6", "-lag-in-frames", "0", "-row-mt", "1"],
            _ => ["-preset", preset, "-tune", "zerolatency", "-x265-params", $"aud=1:repeat-headers=1:bframes=0:keyint={profile.Fps * 2}:min-keyint=1:scenecut=0:open-gop=0:pools=2:frame-threads=1:log-level=error:colorprim={matrix}:transfer={(hdr ? "arib-std-b67" : "bt709")}:colormatrix={(hdr ? "bt2020nc" : "bt709")}:range=limited"]
        });
        string pixels = profile.Chroma444 ? (tenBit ? (codec == "hevc_nvenc" ? "yuv444p16le" : "yuv444p10le") : "yuv444p") :
            codec is "libx265" or "libaom-av1" ? (tenBit ? "yuv420p10le" : "yuv420p") : (tenBit ? "p010le" : "nv12");
        string bitrate = profile.Bitrate.ToString(CultureInfo.InvariantCulture);
        string codecProfile = codec switch
        {
            // QSV and AMF assign different numeric IDs to AV1 Main than libaom.
            "av1_qsv" or "av1_amf" when !profile.Chroma444 => "main",
            _ when av1 => profile.Chroma444 ? "1" : "0",
            "hevc_nvenc" or "hevc_qsv" when profile.Chroma444 => "rext",
            _ when profile.Chroma444 => tenBit ? "main444-10" : "main444-8",
            _ => tenBit ? "main10" : "main"
        };
        args.AddRange(["-pix_fmt", "+" + pixels, "-profile:v", codecProfile, "-color_primaries", matrix,
            "-color_trc", hdr ? "arib-std-b67" : "bt709", "-colorspace", hdr ? "bt2020nc" : "bt709",
            "-color_range", "tv", "-vf", $"scale=in_range={range}:out_range=tv:out_color_matrix={matrix}",
            "-b:v", bitrate, "-maxrate", bitrate, "-bufsize", bitrate, "-g", (av1 ? 1 : profile.Fps * 2).ToString(CultureInfo.InvariantCulture)]);
        if (!av1) args.AddRange(["-bf", "0"]);
        if (!av1 && codec != "libx265")
            args.AddRange(["-bsf:v", hdr ? "hevc_metadata=aud=insert:video_full_range_flag=0:colour_primaries=9:transfer_characteristics=18:matrix_coefficients=9"
                : "hevc_metadata=aud=insert:video_full_range_flag=0:colour_primaries=1:transfer_characteristics=1:matrix_coefficients=1"]);
        args.AddRange(["-flush_packets", "1", "-f", av1 ? "ivf" : "hevc", "pipe:1"]);
        foreach (var argument in args) info.ArgumentList.Add(argument);
        return info;
    }

    private static ProcessStartInfo MakeProcessInfo(string path) => new(path) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };

    internal static async Task<(int ExitCode, string Output)> RunDiagnosticAsync(string path, string[] args, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var children = new ChildProcessJob();
        using var process = new Process { StartInfo = MakeProcessInfo(path) };
        foreach (var argument in args) process.StartInfo.ArgumentList.Add(argument);
        timeout.Token.ThrowIfCancellationRequested();
        process.Start();
        try { children.Add(process); }
        catch { Kill(process); await ReapAsync(process); throw; }
        using var kill = timeout.Token.Register(() => Kill(process));
        var stdout = ReadBoundedAsync(process.StandardOutput, timeout.Token);
        var stderr = ReadBoundedAsync(process.StandardError, timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            return (process.ExitCode, await stdout + await stderr);
        }
        finally { Kill(process); await ObserveAsync(stdout); await ObserveAsync(stderr); await ReapAsync(process); }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken token)
    {
        var buffer = new char[4096];
        var output = new System.Text.StringBuilder();
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), token)) > 0)
        {
            output.Append(buffer, 0, read);
            if (output.Length > 16_384) output.Remove(0, output.Length - 16_384);
        }
        return output.ToString();
    }

    internal async Task PumpAsync(Stream input, Stream output, CancellationToken token)
    {
        try
        {
            if (target.Kind == CaptureTargetKind.Window && profile.EffectiveBitDepth == 8)
                await PumpWindowAsync(input, output, token).ConfigureAwait(false);
            else
                await input.CopyToAsync(output, 64 * 1024, token).ConfigureAwait(false);
        }
        finally { await output.DisposeAsync(); }
    }

    // Sample the existing BGRA pipe in row-sized batches. Keep at most one small
    // preview in flight so JPEG encoding never holds up the live stream.
    private async Task PumpWindowAsync(Stream input, Stream output, CancellationToken token)
    {
        int stride = profile.Width * 4;
        int rows = 65536 / stride;
        var buffer = new byte[rows * stride];
        double scale = Math.Min(1, 320d / Math.Max(profile.Width, profile.Height));
        int width = Math.Max(1, (int)(profile.Width * scale));
        int height = Math.Max(1, (int)(profile.Height * scale));
        long nextPreview = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            byte[]? pixels = Environment.TickCount64 >= nextPreview && Volatile.Read(ref preview) is null
                ? new byte[width * height * 4] : null;
            int y = 0;
            for (int first = 0; first < profile.Height; first += rows)
            {
                int count = Math.Min(rows, profile.Height - first);
                var batch = buffer.AsMemory(0, count * stride);
                int read = await input.ReadAtLeastAsync(batch, batch.Length, throwOnEndOfStream: false, token).ConfigureAwait(false);
                if (read != batch.Length) return;
                await output.WriteAsync(batch, token).ConfigureAwait(false);
                if (pixels is null) continue;
                while (y < height && y * profile.Height / height < first + count)
                {
                    int offset = (y * profile.Height / height - first) * stride;
                    for (int x = 0; x < width; x++)
                        buffer.AsSpan(offset + x * profile.Width / width * 4, 4).CopyTo(pixels.AsSpan((y * width + x) * 4));
                    y++;
                }
            }
            if (pixels is null) continue;
            nextPreview = Environment.TickCount64 + 6000;
            Interlocked.Exchange(ref preview, new WindowPreview(pixels, width, height));
        }
    }

    private async Task PumpGeneratedAsync(Stream output, CancellationToken token)
    {
        using var interval = new PeriodicTimer(TimeSpan.FromSeconds(1d / profile.Fps));
        try
        {
            do { await output.WriteAsync(generatedFrame!, token); }
            while (await interval.WaitForNextTickAsync(token));
        }
        finally { await output.DisposeAsync(); }
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }
    private static async Task ReapAsync(Process process)
    {
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException) { }
    }
    private static async Task ObserveAsync(Task task) { try { await task.WaitAsync(TimeSpan.FromSeconds(5)); } catch { } }

    public ValueTask DisposeAsync()
    {
        disposed.Cancel();
        return ValueTask.CompletedTask;
    }
}
