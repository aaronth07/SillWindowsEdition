using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Sill.Windows.Host;
using Sill.Windows.Audio;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Video;
using Sill.Windows.Viewer;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

// Explicit loopback fixture: all source pixels and identities are generated for this test.
internal static class RecordingLoopbackTests
{
    private const int Width = 640, Height = 360;

    internal static async Task RunAsync(string ffmpeg, string? ffprobe = null)
    {
        if (ffprobe is not null && !File.Exists(ffprobe)) throw new FileNotFoundException("The specified FFprobe executable was not found.", ffprobe);
        ffprobe ??= Path.Combine(Path.GetDirectoryName(ffmpeg)!, "ffprobe.exe");
        if (!File.Exists(ffprobe)) { ffprobe = null; Console.WriteLine("FFprobe unavailable; using FFmpeg stream metadata."); }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var ct = deadline.Token;
        var directory = Directory.CreateTempSubdirectory("sill-recording-loopback-");
        try
        {
            using var hostIdentity = HostIdentity.CreateEphemeral();
            using var viewerIdentity = HostIdentity.CreateEphemeral();
            using var pairing = new PairingManager(hostIdentity, null, "Recording fixture");
            int port = 0, sourceHdr = 1;
            var sdr = Frame(false);
            var hdr = Frame(true);
            await using var host = StreamHost.CreateGeneratedVideoFixture("Recording fixture", ffmpeg,
                () => hostIdentity.CreateSignedHostInfo("Recording fixture", port),
                profile => profile.DynamicRange == VideoDynamicRange.Hlg ? hdr : sdr,
                () => Volatile.Read(ref sourceHdr) == 1);
            await using var server = new LanServer(hostIdentity, pairing, (stream, _, token) => host.RunSessionAsync(stream, token));
            await server.StartAsync(0, ct, loopbackOnly: true);
            port = server.Port;
            host.Start();
            var client = new ViewerClient(viewerIdentity, Path.Combine(directory.FullName, "viewer.dpapi"), ffmpeg);
            await client.PairAsync("127.0.0.1", port, pairing.OpenPairingWindow(port).Code, ct);
            Check(client.IsPaired("127.0.0.1", port), "recording viewer has a pinned paired host");
            var commands = Channel.CreateUnbounded<WireMessage>();
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var selected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int advertised = 0;
            using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await using var recording = new ViewerRecordingSession(ffmpeg,
                () => commands.Writer.TryWrite(ViewerCommands.Keyframe()),
                active => { if (Volatile.Read(ref advertised) >= 1) commands.Writer.TryWrite(ViewerCommands.RecordingNotice(active, 15, 0)); });
            var viewing = client.ViewAsync("127.0.0.1", port, commands.Reader, catalog =>
            {
                Check(catalog.Windows.All(window => window.Id == 1), "catalog contains only the generated source");
                Volatile.Write(ref advertised, catalog.Recordings ?? 0);
                ready.TrySetResult();
                if (SourceChoice.Parse(catalog.Active) == new SourceChoice(SourceKind.Window, 1)) selected.TrySetResult();
            }, frame => frame.Dispose(), connection.Token, initialViewport: new(Width, Height, 15), hdrSurfaceReady: true,
                videoOptions: new(HardwareAcceleration: false), recording: recording);
            try
            {
                await Until(() => ready.Task.IsCompleted, viewing, ct, "initial catalog");
                await ready.Task;
                Check(Volatile.Read(ref advertised) >= 1, "host advertises recording notices");
                Check(commands.Writer.TryWrite(ViewerCommands.SelectSource(new(SourceKind.Window, 1))), "select generated source");
                await Until(() => selected.Task.IsCompleted, viewing, ct, "source selection");
                await selected.Task;
                await Until(() => host.State.Stream is { Hdr: true }, viewing, ct, "initial HLG stream");
                recording.Start(directory.FullName, false);
                await recording.StopAsync();
                Check(recording.State.Files.Count == 0 && Directory.GetFiles(directory.FullName, "*.mp4").Length == 0,
                    "cancel during countdown creates no movie");
                Check(host.State.RecordingDevices?.Count is null or 0, "canceled countdown does not claim active recording");
                recording.Start(directory.FullName, false);
                await Until(() => recording.State.Phase == ViewerRecordingPhase.Recording, viewing, ct, "recording begins");
                await Until(() => host.State.RecordingDevices?.Count == 1, viewing, ct, "host receives recording notice");
                await Task.Delay(1500, ct);
                Volatile.Write(ref sourceHdr, 0);
                await Until(() => host.State.Stream is { Hdr: false, BitDepth: 8 }, viewing, ct, "SDR transition");
                await Task.Delay(2500, ct);
                await connection.CancelAsync();
                try { await viewing; }
                catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException) { }
                Check(recording.State.Phase == ViewerRecordingPhase.Saved, "disconnect finalizes recording: " + recording.State.Detail);
                Check(recording.State.Files.Count >= 2, "format transition saves separate movie parts");
                await Until(() => host.State.RecordingDevices?.Count == 0, Task.Delay(Timeout.Infinite, ct), ct, "disconnect clears host notice");
                var tracks = new List<string>();
                foreach (var file in recording.State.Files)
                {
                    Check(File.Exists(file) && Path.GetExtension(file) == ".mp4", "recorded movie exists");
                    if (ffprobe is not null)
                    {
                        var metadata = await Tool(ffprobe, ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=codec_name,width,height,pix_fmt,color_transfer", "-of", "json", file], ct);
                        using var document = JsonDocument.Parse(metadata);
                        var video = document.RootElement.GetProperty("streams")[0];
                        Check(video.GetProperty("codec_name").GetString() == "hevc" && video.GetProperty("width").GetInt32() == Width && video.GetProperty("height").GetInt32() == Height,
                            "recording stores generated HEVC frame dimensions");
                        string format = video.GetProperty("pix_fmt").GetString()!;
                        tracks.Add(format);
                        if (format.Contains("10")) Check(video.GetProperty("color_transfer").GetString() == "arib-std-b67", "HLG transfer is retained");
                    }
                    else
                    {
                        var metadata = await Inspect(ffmpeg, file, ct);
                        Check(metadata.Contains("Video: hevc", StringComparison.OrdinalIgnoreCase) && metadata.Contains("640x360"),
                            "FFmpeg identifies the generated HEVC frame dimensions");
                        bool tenBit = metadata.Contains("yuv420p10", StringComparison.OrdinalIgnoreCase);
                        tracks.Add(tenBit ? "10" : "8");
                        if (tenBit) Check(metadata.Contains("arib-std-b67", StringComparison.OrdinalIgnoreCase), "HLG transfer is retained");
                    }
                    var decoded = await ToolBytes(ffmpeg, ["-v", "error", "-i", file, "-frames:v", "1", "-vf", "crop=2:2:320:180", "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1"], ct);
                    Check(decoded.Length == 12 && decoded[0] > decoded[1] + 40 && decoded[0] > decoded[2] + 40,
                        "decoded recording retains generated red marker");
                }
                Check(tracks.Any(p => p.Contains("10")) && tracks.Any(p => !p.Contains("10")), "recording includes HLG and SDR parts");
                Console.WriteLine("PASS paired generated recording, countdown cancel, notice, HLG/SDR split, disconnect finalization and decoded pixels.");
            }
            finally
            {
                await connection.CancelAsync();
                try { await viewing; }
                catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException) { }
            }
            await AudioLoopback(ffmpeg, ffprobe, directory.FullName, ct);
        }
        finally { directory.Delete(true); }
    }

    private static async Task AudioLoopback(string ffmpeg, string? ffprobe, string directory, CancellationToken ct)
    {
        await SyntheticAudioClock(ct);
        using var hostIdentity = HostIdentity.CreateEphemeral();
        using var viewerIdentity = HostIdentity.CreateEphemeral();
        using var pairing = new PairingManager(hostIdentity, null, "Audio fixture");
        int port = 0;
        await using var host = new StreamHost("Audio fixture", ffmpeg, true,
            () => hostIdentity.CreateSignedHostInfo("Audio fixture", port), audioCapability: true);
        await using var server = new LanServer(hostIdentity, pairing, (stream, _, token) => host.RunSessionAsync(stream, token));
        await server.StartAsync(0, ct, loopbackOnly: true);
        port = server.Port;
        host.Start();
        var client = new ViewerClient(viewerIdentity, Path.Combine(directory, "audio-viewer.dpapi"), ffmpeg) { AudioMuted = true };
        await client.PairAsync("127.0.0.1", port, pairing.OpenPairingWindow(port).Code, ct);
        var commands = Channel.CreateUnbounded<WireMessage>();
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var selected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var recording = new ViewerRecordingSession(ffmpeg,
            () => commands.Writer.TryWrite(ViewerCommands.Keyframe()),
            active => commands.Writer.TryWrite(ViewerCommands.RecordingNotice(active, 15, 0)));
        var viewing = client.ViewAsync("127.0.0.1", port, commands.Reader, catalog =>
        {
            ready.TrySetResult();
            if (SourceChoice.Parse(catalog.Active) == new SourceChoice(SourceKind.Desktop)) selected.TrySetResult();
        }, frame => frame.Dispose(), connection.Token, initialViewport: new(Width, Height, 15),
            playAudio: false, audioCodec: AudioCodec.Pcm16, audioChannels: 1,
            videoOptions: new(HardwareAcceleration: false), recording: recording);
        try
        {
            await Until(() => ready.Task.IsCompleted, viewing, ct, "audio fixture catalog");
            Check(commands.Writer.TryWrite(ViewerCommands.SelectSource(new(SourceKind.Desktop))), "select generated desktop source");
            await Until(() => selected.Task.IsCompleted, viewing, ct, "audio fixture source selection");
            recording.Start(directory, true);
            await Until(() => recording.State.Phase == ViewerRecordingPhase.Recording, viewing, ct, "audio fixture recording begins without audio format");
            await Task.Delay(800, ct);
            host.ChangeSettings(new(null, null, null, null, null, true, AudioCodec: AudioCodec.Pcm16, AudioChannels: 1));
            await Task.Delay(3500, ct);
            await recording.StopAsync();
            Check(recording.State.Phase == ViewerRecordingPhase.Saved && recording.State.Files.Count == 1,
                "audio recording saves one movie: " + recording.State.Detail);
            var file = recording.State.Files[0];
            var audio = await ToolBytes(ffmpeg, ["-v", "error", "-i", file, "-map", "0:a:0", "-f", "s16le", "-ac", "2", "-ar", "48000", "pipe:1"], ct);
            int frames = audio.Length / 4;
            Check(frames >= 48000 * 3 && audio.Length % 4 == 0, "recorded stereo audio has expected duration");
            double silence = 0, tone = 0, difference = 0;
            int head = Math.Min(12000, frames), tail = Math.Min(48000, frames);
            for (int i = 0; i < head; i++) silence += Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(audio.AsSpan(i * 4)));
            for (int i = frames - tail; i < frames; i++)
            {
                int left = BinaryPrimitives.ReadInt16LittleEndian(audio.AsSpan(i * 4));
                int right = BinaryPrimitives.ReadInt16LittleEndian(audio.AsSpan(i * 4 + 2));
                tone += Math.Abs(left);
                difference += Math.Abs(left - right);
            }
            Check(silence / head < 30, "audio starts silent before the host sends its format");
            Check(tone / tail > 100 && difference / tail < 30, "muted playback still records a nonzero duplicated mono tone in stereo");
            if (ffprobe is not null)
            {
                var metadata = await Tool(ffprobe, ["-v", "error", "-show_entries", "stream=codec_type,codec_name,profile,channels,sample_rate,duration", "-of", "json", file], ct);
                using var document = JsonDocument.Parse(metadata);
                var streams = document.RootElement.GetProperty("streams").EnumerateArray().ToArray();
                var track = streams.Single(s => s.GetProperty("codec_type").GetString() == "audio");
                var video = streams.Single(s => s.GetProperty("codec_type").GetString() == "video");
                Check(track.GetProperty("codec_name").GetString() == "aac" && track.GetProperty("profile").GetString() == "LC" &&
                    track.GetProperty("channels").GetInt32() == 2 && track.GetProperty("sample_rate").GetString() == "48000", "movie contains stereo 48 kHz AAC-LC");
                double audioDuration = double.Parse(track.GetProperty("duration").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
                double videoDuration = double.Parse(video.GetProperty("duration").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
                Console.WriteLine($"Recorded durations: audio={audioDuration:F3}s video={videoDuration:F3}s delta={audioDuration - videoDuration:F3}s decoded={frames / 48000d:F3}s elapsed={recording.State.Elapsed.TotalSeconds:F3}s.");
                Check(Math.Abs(audioDuration - videoDuration) < .25, $"audio and video durations stay aligned (audio={audioDuration:F3}s, video={videoDuration:F3}s, delta={audioDuration - videoDuration:F3}s)");
            }
            else
            {
                var metadata = await Inspect(ffmpeg, file, ct);
                Check(metadata.Contains("Audio: aac (LC)", StringComparison.OrdinalIgnoreCase) && metadata.Contains("48000 Hz, stereo", StringComparison.OrdinalIgnoreCase),
                    "movie contains stereo 48 kHz AAC-LC");
                Check(Math.Abs(frames / 48000d - recording.State.Elapsed.TotalSeconds) < .5, "audio and recorded video duration stay aligned");
            }
            Console.WriteLine("PASS paired silent-start mono PCM, muted playback, recorded stereo AAC-LC and aligned audio/video.");
        }
        finally
        {
            await connection.CancelAsync();
            try { await viewing; }
            catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException) { }
        }
    }

    private static async Task SyntheticAudioClock(CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(TimeSpan.FromSeconds(1.5));
        double firstStamp = 0, lastStamp = 0, firstArrival = 0, lastArrival = 0;
        int blocks = 0;
        try
        {
            await new HostAudioSource(true, 1).RunPcmAsync((samples, stamp) =>
            {
                Check(samples.Length == 960, "synthetic audio produces 10 ms stereo blocks");
                double arrival = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
                if (blocks++ == 0) { firstStamp = stamp; firstArrival = arrival; }
                else Check(stamp - lastStamp >= .0099, "generated audio blocks do not overlap in time");
                lastStamp = stamp; lastArrival = arrival;
            }, stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && !ct.IsCancellationRequested) { }
        double drift = (lastStamp - firstStamp) - (lastArrival - firstArrival);
        Check(blocks > 50 && Math.Abs(drift) < .05, $"synthetic audio clock follows elapsed time (blocks={blocks}, drift={drift:F3}s)");
    }

    private static byte[] Frame(bool hdr)
    {
        var frame = new byte[Width * Height * (hdr ? 8 : 4)];
        for (int i = 0; i < Width * Height; i++)
        {
            if (hdr)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(i * 8), 56000);
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(i * 8 + 2), 8000);
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(i * 8 + 4), 8000);
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(i * 8 + 6), ushort.MaxValue);
            }
            else { frame[i * 4] = 15; frame[i * 4 + 1] = 15; frame[i * 4 + 2] = 240; frame[i * 4 + 3] = 255; }
        }
        return frame;
    }

    private static async Task Until(Func<bool> condition, Task viewing, CancellationToken ct, string label)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (!condition())
        {
            if (viewing.IsCompleted) { await viewing; throw new IOException("Viewer ended before " + label); }
            await Task.Delay(50, timeout.Token);
        }
    }

    private static async Task<string> Tool(string executable, string[] args, CancellationToken ct) =>
        System.Text.Encoding.UTF8.GetString(await ToolBytes(executable, args, ct));

    private static async Task<string> Inspect(string executable, string file, CancellationToken ct)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-hide_banner", "-i", file, "-map", "0:v:0", "-frames:v", "1", "-f", "null", "-" }) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("FFmpeg failed to start.");
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var errors = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.WaitForExitAsync(ct);
            if (process.ExitCode != 0) throw new IOException("FFmpeg could not inspect the recorded movie.");
            return await output + await errors;
        }
        finally { if (!process.HasExited) process.Kill(true); }
    }

    private static async Task<byte[]> ToolBytes(string executable, string[] args, CancellationToken ct)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("Media tool failed to start.");
        using var output = new MemoryStream();
        var read = process.StandardOutput.BaseStream.CopyToAsync(output, ct);
        var errors = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.WaitForExitAsync(ct);
            await read;
            if (process.ExitCode != 0) throw new IOException("Media tool failed: " + await errors);
            return output.ToArray();
        }
        finally { if (!process.HasExited) process.Kill(true); }
    }
}
