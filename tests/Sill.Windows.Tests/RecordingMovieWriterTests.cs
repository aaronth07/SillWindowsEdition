using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Sill.Windows.Video;
using Sill.Windows.Viewer;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class RecordingMovieWriterTests
{
    internal static async Task RunTimestampStressAsync(string ffmpeg, string ffprobe)
    {
        var directory = Directory.CreateTempSubdirectory("sill-recording-timestamp-stress-");
        try
        {
            var fixture = await FixtureAsync(ffmpeg, "hevc8");
            foreach (int preroll in new[] { 0, 1, 5, 60, 240 })
            foreach (bool audioFirst in new[] { false, true })
            {
                string path = Path.Combine(directory.FullName, "preroll-" + preroll + (audioFirst ? "-audio-first" : "-video-first") + ".mp4");
                var times = Enumerable.Range(0, preroll).Select(i => i * .000011)
                    .Concat(Enumerable.Range(0, 30).Select(i => preroll * .000011 + i / 15d)).ToArray();
                const double end = 3.5;
                await using (var writer = await RecordingMovieWriter.StartAsync(ffmpeg, path, fixture.Configuration, true))
                {
                    if (audioFirst) await writer.WriteAudioAsync(Tone(4800), 0);
                    foreach (double timestamp in times) await writer.WriteVideoAsync(fixture.Frame, true, timestamp);
                    if (!audioFirst) await writer.WriteAudioAsync(Tone(4800), 0);
                    await writer.WriteAudioAsync(Tone(4800), 1.5);
                    await writer.CompleteAsync(end);
                }
                using var json = await ProbeAsync(ffprobe, path);
                var streams = json.RootElement.GetProperty("streams");
                var video = streams.EnumerateArray().First(s => s.GetProperty("codec_type").GetString() == "video");
                var audio = streams.EnumerateArray().First(s => s.GetProperty("codec_type").GetString() == "audio");
                var packets = json.RootElement.GetProperty("packets").EnumerateArray().Where(p => p.GetProperty("codec_type").GetString() == "video").ToArray();
                double videoDuration = Number(video, "duration"), audioDuration = Number(audio, "duration");
                double worstPts = packets.Select((packet, i) => Math.Abs(Number(packet, "pts_time") - times[i])).Max();
                Check(packets.Length == times.Length, "timestamp stress recording preserves every video packet");
                // AAC-LC priming and the final 1024-sample packet can extend a fragmented audio track.
                Check(worstPts < .000002 && Math.Abs(videoDuration - end) < .000002 && Math.Abs(audioDuration - videoDuration) < .05,
                    "timestamp stress recording retains timestamps, still duration, and aligned A/V tracks");
            }
            Console.WriteLine("PASS recording dense preroll, variable timestamps, final still, and AAC track duration");
        }
        finally { directory.Delete(recursive: true); }
    }

    // Opt-in: source encoding and verification decoding are excluded from the writer measurement.
    internal static async Task RunPerformanceAsync(string ffmpeg, string? ffprobe = null)
    {
        var directory = Directory.CreateTempSubdirectory("sill-recording-throughput-");
        ffprobe ??= Path.Combine(Path.GetDirectoryName(ffmpeg)!, "ffprobe.exe");
        try
        {
            const int count = 120, fps = 60;
            Console.WriteLine("Generating 120 synthetic 3840x2160 Main10 HEVC frames for recording throughput.");
            var sample = await RunAsync(ffmpeg, ["-v", "error", "-f", "lavfi", "-i", "testsrc2=size=3840x2160:rate=60", "-frames:v", "120",
                "-vf", "scale", "-pix_fmt", "yuv420p10le", "-c:v", "libx265", "-preset", "ultrafast", "-tune", "zerolatency",
                "-x265-params", "info=0:pools=2:frame-threads=1:log-level=error:aud=1:repeat-headers=1:keyint=60:bframes=0:colorprim=bt709:transfer=bt709:colormatrix=bt709:range=limited",
                "-f", "hevc", "-"], TimeSpan.FromSeconds(90));
            var frames = new List<(byte[] Payload, bool Keyframe)>();
            byte[]? config = null;
            void Emit(byte[] payload, bool keyframe, byte[]? parameters) { config ??= parameters; frames.Add((payload, keyframe)); }
            var parser = new HevcAnnexBReader();
            parser.Append(sample.Output, Emit); parser.Complete(Emit);
            Check(frames.Count == count, "4K60 recording input has exactly 120 encoded frames");
            var configuration = HevcConfiguration.Parse(config!);
            Check(configuration?.BitDepth == 10 && configuration.Sdr10 is { Width: 3840, Height: 2160 },
                "4K60 recording input is actual Main10 3840x2160 HEVC");
            string path = Path.Combine(directory.FullName, "recording-4k60.mp4");
            byte[] sound = Tone(48000 / fps);
            var elapsed = Stopwatch.StartNew();
            await using (var writer = await RecordingMovieWriter.StartAsync(ffmpeg, path, config!, true))
            {
                for (int i = 0; i < count; i++)
                {
                    await writer.WriteVideoAsync(frames[i].Payload, frames[i].Keyframe, i / (double)fps);
                    await writer.WriteAudioAsync(sound, i / (double)fps);
                }
                await writer.CompleteAsync(count / (double)fps);
                elapsed.Stop();
            }
            var copied = await RunAsync(ffmpeg, ["-v", "error", "-i", path, "-map", "0:v:0", "-c:v", "copy", "-f", "framecrc", "-"]);
            Check(Encoding.UTF8.GetString(copied.Output).Split('\n').Count(line => line.StartsWith("0,", StringComparison.Ordinal)) == count,
                "4K60 recording preserves every received compressed frame");
            await RunAsync(ffmpeg, ["-v", "error", "-xerror", "-i", path, "-map", "0:v:0", "-map", "0:a:0", "-f", "null", "-"], TimeSpan.FromSeconds(60));
            if (File.Exists(ffprobe))
            {
                var result = await RunAsync(ffprobe, ["-v", "error", "-count_frames", "-show_streams", "-of", "json", path], TimeSpan.FromSeconds(60));
                using var json = JsonDocument.Parse(result.Output);
                var streams = json.RootElement.GetProperty("streams");
                var video = streams.EnumerateArray().First(s => s.GetProperty("codec_type").GetString() == "video");
                var audio = streams.EnumerateArray().First(s => s.GetProperty("codec_type").GetString() == "audio");
                Check(video.GetProperty("width").GetInt32() == 3840 && video.GetProperty("height").GetInt32() == 2160 &&
                    video.GetProperty("profile").GetString() == "Main 10" && video.GetProperty("nb_read_frames").GetString() == count.ToString(CultureInfo.InvariantCulture),
                    "4K60 recording decodes all Main10 frames at original dimensions");
                Check(Math.Abs(Number(video, "duration") - 2) < .002, "4K60 recording length matches the received two-second timeline");
                bool aacLc = audio.TryGetProperty("profile", out var profile) ? profile.GetString() == "LC" :
                    audio.TryGetProperty("mime_codec_string", out var mime) && mime.GetString() == "mp4a.40.2";
                Check(audio.GetProperty("codec_name").GetString() == "aac" && aacLc &&
                    audio.GetProperty("sample_rate").GetString() == "48000" && audio.GetProperty("channels").GetInt32() == 2,
                    "4K60 recording preserves 48 kHz stereo sound as AAC-LC");
            }
            else Console.WriteLine("SKIP 4K60 recording stream metadata and decoded-frame count: supply ffprobe beside ffmpeg or pass its path.");
            double inputMiB = sample.Output.Length / (1024d * 1024), outputMiB = new FileInfo(path).Length / (1024d * 1024);
            Console.WriteLine(FormattableString.Invariant($"PASS recording 4K60 throughput: {count} frames, 2.000s timeline, {inputMiB:F2} MiB compressed input, {outputMiB:F2} MiB MP4; writer {elapsed.Elapsed.TotalMilliseconds:F1} ms, {count / elapsed.Elapsed.TotalSeconds:F1} frames/s ({2 / elapsed.Elapsed.TotalSeconds:F2}x realtime), including startup, AAC, and finalization."));
        }
        finally { directory.Delete(recursive: true); }
    }

    internal static async Task RunFfmpegAsync(string ffmpeg, string? ffprobe = null)
    {
        var directory = Directory.CreateTempSubdirectory("sill-recording-tests-");
        ffprobe ??= Path.Combine(Path.GetDirectoryName(ffmpeg)!, "ffprobe.exe");
        try
        {
            foreach (var format in new[] { "hevc8", "hevc10", "hevc444", "hevc44410", "hlg", "av1", "av110", "av1444", "av144410" })
            {
                var (configuration, frame) = await FixtureAsync(ffmpeg, format);
                string path = Path.Combine(directory.FullName, format + ".mp4");
                bool audio = format is "hevc8" or "hlg" or "av1";
                await using (var writer = await RecordingMovieWriter.StartAsync(ffmpeg, path, configuration, audio))
                {
                    await writer.WriteVideoAsync(frame, true, 0);
                    if (audio) await writer.WriteAudioAsync(Tone(4800), .1);
                    await writer.WriteVideoAsync(frame, true, .1);
                    await writer.WriteVideoAsync(frame, true, .45);
                    await writer.CompleteAsync(1.8);
                }
                byte[] movie = await File.ReadAllBytesAsync(path);
                Check(Encoding.ASCII.GetString(movie).Contains("moof", StringComparison.Ordinal), "recording uses fragmented MP4");
                var decoded = await RunAsync(ffmpeg, ["-v", "error", "-xerror", "-i", path, "-map", "0:v:0", "-f", "framecrc", "-"]);
                Check(Encoding.UTF8.GetString(decoded.Output).Split('\n').Count(line => line.StartsWith("0,", StringComparison.Ordinal)) == 3,
                    "recording decodes every received " + format + " frame");
                var copied = await RunAsync(ffmpeg, ["-v", "error", "-i", path, "-map", "0:v:0", "-c:v", "copy", "-f", "framecrc", "-"]);
                var durations = Encoding.UTF8.GetString(copied.Output).Split('\n').Where(line => line.StartsWith("0,", StringComparison.Ordinal)).ToArray();
                Check(durations.Length == 3, "recording retains compressed sample count");
                if (audio)
                {
                    var sound = await RunAsync(ffmpeg, ["-v", "error", "-i", path, "-map", "0:a:0", "-f", "s16le", "-"]);
                    Check(Rms(sound.Output, .12, .18) > 100 && Rms(sound.Output, .4, 1.6) < 3,
                        "AAC recording retains source sound and fills the silent tail");
                }
                if (File.Exists(ffprobe)) await InspectAsync(ffprobe, path, format, audio);
                Console.WriteLine("PASS recording " + format + (audio ? " with AAC-LC" : " without audio"));
            }
            if (!File.Exists(ffprobe)) Console.WriteLine("SKIP recording JSON metadata assertions: supply ffprobe beside ffmpeg or pass its path.");

            var fixture = await FixtureAsync(ffmpeg, "hevc8");
            string single = Path.Combine(directory.FullName, "still.mp4");
            await using (var writer = await RecordingMovieWriter.StartAsync(ffmpeg, single, fixture.Configuration, true))
            {
                await writer.WriteVideoAsync(fixture.Frame, true, 0);
                await writer.CompleteAsync(2.5);
            }
            if (File.Exists(ffprobe))
            {
                using var json = await ProbeAsync(ffprobe, single);
                var video = json.RootElement.GetProperty("streams").EnumerateArray().First(s => s.GetProperty("codec_type").GetString() == "video");
                Check(Math.Abs(Number(video, "duration") - 2.5) < .05, "single received frame retains still-frame recording duration");
                Check(json.RootElement.GetProperty("streams").GetArrayLength() == 2, "enabled audio produces silence when source audio is absent");
            }
            await CheckFailuresAsync(ffmpeg, directory.FullName, fixture.Configuration, fixture.Frame);
            await CheckPartialAsync(ffmpeg, ffprobe, directory.FullName, fixture.Configuration, fixture.Frame);
            await CheckDependentFramesAsync(ffmpeg, directory.FullName);
            await CheckPrefixesAsync(ffmpeg, directory.FullName);
            if (File.Exists(ffprobe)) await RunTimestampStressAsync(ffmpeg, ffprobe);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task CheckPrefixesAsync(string ffmpeg, string directory)
    {
        var sample = await RunAsync(ffmpeg, ["-v", "error", "-f", "lavfi", "-i", "color=size=64x64:rate=1", "-frames:v", "1",
            "-c:v", "libx265", "-preset", "ultrafast", "-x265-params", "info=0:pools=1:frame-threads=1:log-level=error:aud=1:repeat-headers=1", "-f", "hevc", "-"]);
        byte[]? config = null, frame = null;
        void Emit(byte[] payload, bool keyframe, byte[]? parameters) { config = parameters; frame = payload; }
        var parser = new HevcAnnexBReader();
        parser.Append(sample.Output, Emit); parser.Complete(Emit);
        foreach (int size in new[] { 1, 2 })
        {
            var configuration = config!.ToArray(); configuration[0] = (byte)size;
            using var shorter = new MemoryStream();
            for (int offset = 0; offset < frame!.Length;)
            {
                int length = BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(offset));
                Check(size == 2 || length <= 255, "short HEVC prefix fixture fits the requested prefix size");
                shorter.Write(frame.AsSpan(offset + 4 - size, size + length));
                offset += 4 + length;
            }
            string path = Path.Combine(directory, "prefix" + size + ".mp4");
            await using (var writer = await RecordingMovieWriter.StartAsync(ffmpeg, path, configuration, false))
            {
                await writer.WriteVideoAsync(shorter.ToArray(), true, 0);
                await writer.CompleteAsync(.2);
            }
            var decoded = await RunAsync(ffmpeg, ["-v", "error", "-xerror", "-i", path, "-f", "framecrc", "-"]);
            Check(Encoding.UTF8.GetString(decoded.Output).Contains("0,", StringComparison.Ordinal), "recording accepts supported HEVC length-prefix sizes");
        }
        Console.WriteLine("PASS recording one-byte and two-byte HEVC prefixes");
    }

    private static async Task CheckDependentFramesAsync(string ffmpeg, string directory)
    {
        var sample = await RunAsync(ffmpeg, ["-v", "error", "-f", "lavfi", "-i", "testsrc2=size=64x64:rate=10", "-frames:v", "8",
            "-c:v", "libx265", "-preset", "ultrafast", "-tune", "zerolatency", "-x265-params",
            "pools=1:frame-threads=1:log-level=error:aud=1:repeat-headers=1:keyint=30:bframes=0", "-f", "hevc", "-"]);
        var frames = new List<(byte[] Payload, bool Keyframe)>();
        byte[]? config = null;
        void Emit(byte[] payload, bool keyframe, byte[]? parameters) { config ??= parameters; frames.Add((payload, keyframe)); }
        var parser = new HevcAnnexBReader();
        parser.Append(sample.Output, Emit); parser.Complete(Emit);
        Check(frames.Count == 8 && frames.Skip(1).All(f => !f.Keyframe), "recording regression fixture includes dependent HEVC frames");
        string path = Path.Combine(directory, "dependent.mp4");
        await using (var writer = await RecordingMovieWriter.StartAsync(ffmpeg, path, config!, false))
        {
            for (int i = 0; i < frames.Count; i++) await writer.WriteVideoAsync(frames[i].Payload, frames[i].Keyframe, i * .1);
            await writer.CompleteAsync(2);
        }
        var decoded = await RunAsync(ffmpeg, ["-v", "error", "-xerror", "-i", path, "-f", "framecrc", "-"]);
        Check(Encoding.UTF8.GetString(decoded.Output).Split('\n').Count(line => line.StartsWith("0,", StringComparison.Ordinal)) == 8,
            "recording preserves and decodes HEVC dependent frames");
        Console.WriteLine("PASS recording dependent HEVC frame sequence");
    }

    private static double Rms(byte[] pcm, double from, double to)
    {
        int start = (int)(from * 48000) * 4, end = Math.Min(pcm.Length, (int)(to * 48000) * 4);
        Check(end > start, "recording contains the expected PCM duration");
        double sum = 0;
        for (int i = start; i < end; i += 2)
        {
            double value = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i));
            sum += value * value;
        }
        return Math.Sqrt(sum / ((end - start) / 2));
    }

    private static async Task CheckPartialAsync(string ffmpeg, string ffprobe, string directory, byte[] config, byte[] frame)
    {
        foreach (bool audio in new[] { false, true })
        {
            string path = Path.Combine(directory, audio ? "partial-audio.mp4" : "partial.mp4");
            await using (var writer = await RecordingMovieWriter.StartAsync(ffmpeg, path, config, audio))
            {
                for (int i = 0; i < 40; i++)
                {
                    await writer.WriteVideoAsync(frame, true, i * .1);
                    await writer.AdvanceSilenceAsync(i * .1);
                }
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (new FileInfo(path).Length < 1000) await Task.Delay(25, timeout.Token);
                await Task.Delay(100, timeout.Token);
                string snapshot = Path.Combine(directory, audio ? "live-audio.mp4" : "live.mp4");
                await using (var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                await using (var copy = File.Create(snapshot)) await source.CopyToAsync(copy, timeout.Token);
                var decode = await RunAsync(ffmpeg, ["-v", "error", "-i", snapshot, "-map", "0:v:0", "-f", "framecrc", "-"]);
                Check(Encoding.UTF8.GetString(decode.Output).Split('\n').Any(line => line.StartsWith("0,", StringComparison.Ordinal)),
                    "in-progress fragmented recording contains playable video");
                if (File.Exists(ffprobe))
                {
                    using var probe = await ProbeAsync(ffprobe, snapshot);
                    Check(probe.RootElement.GetProperty("packets").GetArrayLength() > 0, "in-progress recording contains committed packets");
                }
            }
            var afterAbort = await RunAsync(ffmpeg, ["-v", "error", "-i", path, "-map", "0:v:0", "-f", "framecrc", "-"]);
            Check(Encoding.UTF8.GetString(afterAbort.Output).Contains("0,", StringComparison.Ordinal), "aborted recording preserves playable committed fragments");
        }
        Console.WriteLine("PASS playable in-progress and aborted fragmented recordings with optional sound");
    }

    private static async Task InspectAsync(string ffprobe, string path, string format, bool audio)
    {
        using var json = await ProbeAsync(ffprobe, path);
        var streams = json.RootElement.GetProperty("streams");
        var video = streams.EnumerateArray().First(s => s.GetProperty("codec_type").GetString() == "video");
        Check(video.GetProperty("codec_name").GetString() == (format.StartsWith("av1", StringComparison.Ordinal) ? "av1" : "hevc"), "recording preserves negotiated codec");
        Check(video.GetProperty("pix_fmt").GetString() == (format.Contains("444", StringComparison.Ordinal) ?
            format.Contains("10", StringComparison.Ordinal) ? "yuv444p10le" : "yuv444p" :
            format.Contains("10", StringComparison.Ordinal) || format == "hlg" ? "yuv420p10le" : "yuv420p"), "recording preserves bit depth and chroma");
        if (format == "hlg")
        {
            Check(video.GetProperty("color_transfer").GetString() == "arib-std-b67" && video.GetProperty("color_primaries").GetString() == "bt2020",
                "recording preserves HLG and BT.2020 signaling");
        }
        var packets = json.RootElement.GetProperty("packets").EnumerateArray().Where(p => p.GetProperty("codec_type").GetString() == "video").ToArray();
        Check(packets.Length == 3, "recording packet count matches received frames");
        double offset = Number(packets[0], "pts_time");
        Check(Math.Abs(Number(packets[1], "pts_time") - offset - .1) < .002 && Math.Abs(Number(packets[2], "pts_time") - offset - .45) < .002,
            "recording preserves variable frame timestamps");
        Check(Math.Abs(Number(packets[2], "duration_time") - 1.35) < .002, "recording preserves final still-frame duration");
        Check(Math.Abs(Number(video, "duration") - 1.8) < .05, "recording duration includes held final frame");
        Check(streams.GetArrayLength() == (audio ? 2 : 1), "recording audio track follows preference");
        if (audio)
        {
            var sound = streams.EnumerateArray().First(s => s.GetProperty("codec_type").GetString() == "audio");
            Check(sound.GetProperty("codec_name").GetString() == "aac" && sound.GetProperty("profile").GetString() == "LC" &&
                sound.GetProperty("sample_rate").GetString() == "48000" && sound.GetProperty("channels").GetInt32() == 2,
                "recording audio is 48 kHz stereo AAC-LC");
            Check(Math.Abs(Number(sound, "duration") - 1.8) < .06, "recording fills audio gaps and silent tail");
        }
    }

    private static async Task CheckFailuresAsync(string ffmpeg, string directory, byte[] config, byte[] frame)
    {
        string existing = Path.Combine(directory, "existing.mp4");
        await File.WriteAllTextAsync(existing, "existing file");
        await ExpectAsync<IOException>(() => RecordingMovieWriter.StartAsync(ffmpeg, existing, config, false));
        Check(await File.ReadAllTextAsync(existing) == "existing file", "recording cannot overwrite an existing file");
        string missing = Path.Combine(directory, "missing.mp4");
        await ExpectAsync<System.ComponentModel.Win32Exception>(() => RecordingMovieWriter.StartAsync(Path.Combine(directory, "missing.exe"), missing, config, false));
        Check(!File.Exists(missing), "failed muxer start releases empty output reservation");
        string empty = Path.Combine(directory, "empty.mp4");
        await using (await RecordingMovieWriter.StartAsync(ffmpeg, empty, config, false)) { }
        Check(!File.Exists(empty), "aborted recording removes its empty output reservation");
        await using (var writer = await RecordingMovieWriter.StartAsync(ffmpeg, empty, config, false))
            await writer.WriteVideoAsync(frame, true, 0);
        Check(!File.Exists(empty), "aborted recording removes an output with no committed video sample");
        string invalid = Path.Combine(directory, "invalid.mp4");
        await using (var writer = await RecordingMovieWriter.StartAsync(ffmpeg, invalid, config, false))
        {
            await ExpectAsync<InvalidDataException>(() => writer.WriteVideoAsync(frame, false, 0));
            await ExpectAsync<ArgumentOutOfRangeException>(() => writer.WriteVideoAsync(frame, true, double.NaN));
            await writer.WriteVideoAsync(frame, true, 0);
            await ExpectAsync<InvalidDataException>(() => writer.WriteVideoAsync(frame, true, 0));
            await ExpectAsync<InvalidOperationException>(() => writer.WriteAudioAsync(new byte[4], 0));
            await writer.CompleteAsync(.2);
            await ExpectAsync<InvalidOperationException>(() => writer.WriteVideoAsync(frame, true, .3));
        }
        await using (var writer = await RecordingMovieWriter.StartAsync(ffmpeg, Path.Combine(directory, "audio-validation.mp4"), config, true))
        {
            await ExpectAsync<InvalidDataException>(() => writer.WriteAudioAsync(new byte[3], 0));
            await ExpectAsync<InvalidDataException>(() => writer.WriteAudioAsync(new byte[48000 * 4 + 4], 0));
            await writer.WriteVideoAsync(frame, true, 0);
            await writer.AdvanceSilenceAsync(.2);
            await ExpectAsync<InvalidDataException>(() => writer.WriteAudioAsync(new byte[4], .1));
            await writer.WriteAudioAsync(new byte[4], .2);
            await writer.CompleteAsync(.3);
        }
        Console.WriteLine("PASS recording validation, file collision, and process-start cleanup");
    }

    private static async Task<(byte[] Configuration, byte[] Frame)> FixtureAsync(string ffmpeg, string format)
    {
        bool av1 = format.StartsWith("av1", StringComparison.Ordinal);
        bool hlg = format == "hlg", ten = hlg || format.Contains("10", StringComparison.Ordinal), chroma = format.Contains("444", StringComparison.Ordinal);
        string pixels = chroma ? ten ? "yuv444p10le" : "yuv444p" : ten ? "yuv420p10le" : "yuv420p";
        List<string> args = ["-v", "error", "-f", "lavfi", "-i", "testsrc2=size=64x64:rate=10", "-frames:v", "1", "-threads", "2",
            "-vf", "scale", "-pix_fmt", pixels, "-c:v", av1 ? "libaom-av1" : "libx265"];
        args.AddRange(av1 ? ["-usage", "realtime", "-cpu-used", "8", "-lag-in-frames", "0"] :
            new[] { "-preset", "ultrafast", "-x265-params", "pools=1:frame-threads=1:log-level=error:aud=1:repeat-headers=1:keyint=30:bframes=0" +
                (hlg ? ":colorprim=bt2020:transfer=arib-std-b67:colormatrix=bt2020nc:range=limited" : ":colorprim=bt709:transfer=bt709:colormatrix=bt709:range=limited") });
        args.AddRange(["-color_primaries", hlg ? "bt2020" : "bt709", "-color_trc", hlg ? "arib-std-b67" : "bt709", "-colorspace", hlg ? "bt2020nc" : "bt709", "-f", av1 ? "ivf" : "hevc", "-"]);
        var encoded = await RunAsync(ffmpeg, args);
        if (av1)
        {
            byte[] configuration = new byte[40];
            "SAV1"u8.CopyTo(configuration); configuration[4] = 1; configuration[5] = (byte)(ten ? 10 : 8); configuration[6] = (byte)(chroma ? 1 : 0);
            encoded.Output.AsSpan(0, 32).CopyTo(configuration.AsSpan(8));
            return (configuration, encoded.Output.AsSpan(32).ToArray());
        }
        byte[]? config = null, frame = null;
        var parser = new HevcAnnexBReader();
        void Emit(byte[] payload, bool keyframe, byte[]? parameters) { config = parameters; frame = payload; }
        parser.Append(encoded.Output, Emit); parser.Complete(Emit);
        return (config ?? throw new InvalidDataException("Missing test configuration."), frame ?? throw new InvalidDataException("Missing test frame."));
    }

    private static byte[] Tone(int frames)
    {
        byte[] pcm = new byte[frames * 4];
        for (int i = 0; i < frames; i++)
        {
            short value = (short)(Math.Sin(2 * Math.PI * 440 * i / 48000) * 4096);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 4), value);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 4 + 2), value);
        }
        return pcm;
    }

    private static double Number(JsonElement element, string name) => double.Parse(element.GetProperty(name).GetString()!, CultureInfo.InvariantCulture);

    private static async Task<JsonDocument> ProbeAsync(string ffprobe, string path)
    {
        var result = await RunAsync(ffprobe, ["-v", "error", "-show_streams", "-show_packets", "-of", "json", path]);
        return JsonDocument.Parse(result.Output);
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    private static async Task<(byte[] Output, string Error)> RunAsync(string executable, IEnumerable<string> arguments, TimeSpan? limit = null)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("The media test process could not start.");
        using var timeout = new CancellationTokenSource(limit ?? TimeSpan.FromSeconds(20));
        using var output = new MemoryStream();
        var reading = process.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            await reading;
            string error = await errors;
            if (process.ExitCode != 0) throw new InvalidOperationException("The media test process failed: " + error);
            return (output.ToArray(), error);
        }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }
}
