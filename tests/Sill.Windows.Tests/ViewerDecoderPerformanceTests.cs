using System.Buffers.Binary;
using System.Diagnostics;
using Sill.Windows.Video;
using Sill.Windows.Viewer;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class ViewerDecoderPerformanceTests
{
    internal static async Task RunAsync(string ffmpeg, bool benchmark = false)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        foreach (bool hdr in new[] { false, true })
        {
            byte[] sample = await EncodeAsync(ffmpeg, 1280, 720, 1, hdr, timeout.Token);
            if (!hdr) await VerifyBgraRowsAsync(ffmpeg, sample, timeout.Token);
            // Leave stdin open. A stationary desktop may send only one frame.
            foreach (int acceleration in new[] { 0, 1 })
            {
                bool hardware = acceleration != 0;
                string? device = null;
                var first = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                var clock = Stopwatch.StartNew();
                await using var decoder = new HevcViewerDecoder(ffmpeg, frame =>
                {
                    using (frame)
                    {
                        Check(hdr ? frame.Hlg is not null : frame.Bgra is { Width: 1280, Height: 720 }, "single-frame pixel format");
                        first.TrySetResult(frame.DecodeMode);
                    }
                }, timeout.Token, hdr ? new(1280, 720, 0) : null, hardware, device);
                await decoder.WriteAsync(sample, timeout.Token);
                var ended = await Task.WhenAny(first.Task, decoder.Completion).WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
                await ended;
                string mode = await first.Task;
                Console.WriteLine($"LIVE {(hdr ? "HDR" : "SDR")} single frame before EOF: {clock.Elapsed.TotalMilliseconds:0} ms, {mode}");
                Check(hardware || mode == "Software HEVC", "explicit software decoding");
            }
        }
        foreach (bool hdr in new[] { false, true })
        {
            byte[] sample = await EncodeAsync(ffmpeg, 1280, 720, 1, hdr, timeout.Token);
            var packets = new List<EncodedVideoFrame>();
            var parser = new HevcAnnexBReader();
            void Emit(byte[] bytes, bool key, byte[]? parameters) => packets.Add(new(bytes, key, 0, parameters));
            parser.Append(sample, Emit); parser.Complete(Emit);
            var first = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock = Stopwatch.StartNew();
            await using var session = new ViewerVideoSession(ffmpeg, frame => { using (frame) first.TrySetResult(frame.DecodeMode); },
                () => { }, true, timeout.Token, hardwareMethod: "sill-test-unavailable");
            Check(await session.ConfigureAsync(packets[0].ParameterSets!), "software fallback configuration");
            Check(await session.WriteAsync(packets[0].Payload, true, timeout.Token) == true, "software fallback first frame accepted");
            var ended = await Task.WhenAny(first.Task, session.Completion).WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
            await ended;
            Check(await first.Task == "Software HEVC", "decoder startup failure restarts software and replays the keyframe");
            Console.WriteLine($"FALLBACK {(hdr ? "HDR" : "SDR")} unavailable hardware acceleration to software: {clock.Elapsed.TotalMilliseconds:0} ms, first frame before EOF");
        }
        Check(await HevcViewerDecoder.SupportsHdrAsync(ffmpeg, timeout.Token, hardwareMethod: "sill-test-unavailable"),
            "HDR capability probe retries software after a hardware initialization failure");
        await CheckBgraFramingAsync();
        await CheckSdr10ConfigurationAsync(ffmpeg, timeout.Token);
        await CheckSdr10SessionAsync(ffmpeg, timeout.Token);
        if (!benchmark) return;
        await PacedAsync(ffmpeg, timeout.Token);
        foreach (var (width, height, count) in new[] { (1920, 1080, 90), (3840, 2160, 60) })
        foreach (bool hdr in new[] { false, true })
        {
            byte[] sample = await EncodeAsync(ffmpeg, width, height, count, hdr, timeout.Token);
            foreach (string mode in new[] { "previous", "software", "automatic" })
                await MeasureAsync(ffmpeg, sample, width, height, count, hdr, mode, timeout.Token);
        }
    }

    private static async Task PacedAsync(string ffmpeg, CancellationToken ct)
    {
        foreach (var (width, height) in new[] { (1920, 1080), (3840, 2160) })
        foreach (string format in new[] { "SDR", "SDR10", "HDR" })
        {
            bool hdr = format == "HDR", highPrecision = format == "SDR10";
            byte[] sample = await EncodeAsync(ffmpeg, width, height, 90, hdr, ct, highPrecision);
            var packets = new List<EncodedVideoFrame>();
            var parser = new HevcAnnexBReader();
            void Emit(byte[] bytes, bool key, byte[]? parameters) => packets.Add(new(bytes, key, 0, parameters));
            parser.Append(sample, Emit); parser.Complete(Emit);
            foreach (bool hardware in new[] { false, true })
            {
                var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                int count = 0;
                string actual = "";
                long[] scheduled = new long[packets.Count];
                double[] delays = new double[packets.Count];
                await using var session = new ViewerVideoSession(ffmpeg, frame =>
                {
                    using (frame)
                    {
                        int index = Interlocked.Increment(ref count) - 1;
                        if (index >= delays.Length) return;
                        Check(hdr ? frame.Hlg is not null : highPrecision ? frame.Sdr10 is not null : frame.Bgra is not null,
                            "paced output pixel format");
                        actual = frame.DecodeMode;
                        delays[index] = Stopwatch.GetElapsedTime(Volatile.Read(ref scheduled[index])).TotalMilliseconds;
                        if (index + 1 == packets.Count) all.TrySetResult();
                    }
                }, () => { }, true, ct, hardwareAcceleration: hardware, highPrecisionOutput: highPrecision);
                long started = Stopwatch.GetTimestamp();
                var clock = Stopwatch.StartNew();
                for (int i = 0; i < packets.Count; i++)
                {
                    double wait = i * 1000d / 60 - clock.Elapsed.TotalMilliseconds;
                    if (wait > 0) await Task.Delay(TimeSpan.FromMilliseconds(wait), ct);
                    var packet = packets[i];
                    if (packet.ParameterSets is not null) Check(await session.ConfigureAsync(packet.ParameterSets), "paced configuration");
                    // Include producer backpressure in the delay from the intended arrival time.
                    Volatile.Write(ref scheduled[i], started + i * Stopwatch.Frequency / 60);
                    // Frame validation converts length prefixes to Annex B in place.
                    var write = session.WriteAsync((byte[])packet.Payload.Clone(), packet.IsKeyframe, ct).AsTask();
                    await await Task.WhenAny(write, session.Completion).WaitAsync(TimeSpan.FromSeconds(10), ct);
                    Check(await write == true, "paced packet accepted");
                }
                await await Task.WhenAny(all.Task, session.Completion).WaitAsync(TimeSpan.FromSeconds(10), ct);
                double[] steady = delays.Skip(30).Order().ToArray();
                Console.WriteLine($"PACED {width}x{height} {format} {(hardware ? "automatic" : "software")} 60 fps, {count} frames before EOF: first {delays[0]:0} ms, final {delays[^1]:0} ms, steady p50 {steady[steady.Length / 2]:0} ms, p95 {steady[(int)(steady.Length * .95)]:0} ms, {actual}");
            }
        }
    }
    private static async Task CheckSdr10SessionAsync(string ffmpeg, CancellationToken ct)
    {
        var displayed = System.Threading.Channels.Channel.CreateUnbounded<string>();
        await using var session = new ViewerVideoSession(ffmpeg, frame =>
        {
            using (frame) displayed.Writer.TryWrite(frame.Sdr10 is not null ? "SDR10" : frame.Hlg is not null ? "HDR" : frame.Bgra is not null ? "SDR" : "RGB16");
        }, () => { }, true, ct, hardwareAcceleration: false, highPrecisionOutput: true);
        foreach (string format in new[] { "SDR10", "HDR", "SDR", "SDR10" })
        {
            byte[] sample = await EncodeAsync(ffmpeg, 128, 72, 1, format == "HDR", ct, format == "SDR10");
            var packets = new List<EncodedVideoFrame>();
            var parser = new HevcAnnexBReader();
            void Emit(byte[] bytes, bool key, byte[]? sets) => packets.Add(new(bytes, key, 0, sets));
            parser.Append(sample, Emit); parser.Complete(Emit);
            Check(await session.ConfigureAsync(packets[0].ParameterSets!), "SDR10 format switch configuration");
            Check(await session.WriteAsync(packets[0].Payload, true, ct) == true, "SDR10 format switch frame");
            var next = displayed.Reader.ReadAsync(ct).AsTask();
            await await Task.WhenAny(next, session.Completion).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Check(await next == format, "SDR10, HDR and BGRA stay distinct across configuration switches");
        }
    }
    private static async Task CheckSdr10ConfigurationAsync(string ffmpeg, CancellationToken ct)
    {
        foreach (string parameters in new[] { "", ":range=full", ":colormatrix=bt2020nc", ":transfer=iec61966-2-1" })
        {
            byte[] sample = await EncodeAsync(ffmpeg, 128, 72, 1, false, ct, highPrecision: true, x265Overrides: parameters);
            byte[]? configuration = null;
            var parser = new HevcAnnexBReader();
            void Emit(byte[] bytes, bool key, byte[]? sets) => configuration ??= sets;
            parser.Append(sample, Emit); parser.Complete(Emit);
            var format = HevcConfiguration.Parse(configuration!)!;
            Check(parameters.Length == 0
                ? format is { Sdr10: { Width: 128, Height: 72 }, Hlg: null, UnsupportedHdr: false }
                : format.Sdr10 is null, "native SDR10 requires limited-range BT.709 metadata");
        }
    }
    private static async Task CheckBgraFramingAsync()
    {
        byte[] header = new byte[54];
        header[0] = (byte)'B'; header[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(2), 70);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(10), 54);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(18), 2);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(22), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(26), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(28), 32);
        byte[] pixels = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        using var stream = new MemoryStream([.. header, .. pixels, .. header, .. pixels]);
        int frames = 0;
        try
        {
            await HevcViewerDecoder.ReadBgraFramesAsync(stream, frame =>
            {
                using (frame)
                {
                    Check(frame.Bgra is { Width: 2, Height: 2 } && frame.Data.AsSpan(0, 16).SequenceEqual(pixels), "BGRA frame boundary and pixels");
                    frames++;
                }
            }, default);
        }
        catch (EndOfStreamException) { }
        Check(frames == 2, "two complete BGRA frames");
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(18), int.MaxValue);
        try
        {
            await HevcViewerDecoder.ReadBgraFramesAsync(new MemoryStream(header), _ => throw new Exception("Invalid BMP delivered."), default);
            throw new Exception("Invalid BMP accepted.");
        }
        catch (InvalidDataException) { }
    }

    internal static async Task<byte[]> EncodeAsync(string ffmpeg, int width, int height, int count, bool hdr, CancellationToken ct, bool highPrecision = false, string? x265Overrides = null)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", $"testsrc2=size={width}x{height}:rate=60",
            "-frames:v", count.ToString(), "-c:v", "libx265", "-preset", "ultrafast", "-tune", "zerolatency", "-pix_fmt", hdr || highPrecision ? "yuv420p10le" : "yuv420p",
            "-x265-params", "aud=1:repeat-headers=1:bframes=0:pools=2:frame-threads=1:log-level=error" + (hdr ? ":colorprim=bt2020:transfer=arib-std-b67:colormatrix=bt2020nc:range=limited" : highPrecision ? ":colorprim=bt709:transfer=bt709:colormatrix=bt709:range=limited" : "") + x265Overrides };
        if (hdr) args.AddRange(["-color_primaries", "bt2020", "-color_trc", "arib-std-b67", "-colorspace", "bt2020nc", "-color_range", "tv"]);
        if (highPrecision) args.AddRange(["-color_primaries", "bt709", "-color_trc", "bt709", "-colorspace", "bt709", "-color_range", "tv"]);
        args.AddRange(["-f", "hevc", "pipe:1"]);
        using var process = Start(ffmpeg, args);
        using var children = new ChildProcessJob(); children.Add(process);
        using var kill = ct.Register(() => { if (!process.HasExited) process.Kill(true); });
        using var output = new MemoryStream();
        var errors = process.StandardError.ReadToEndAsync(ct);
        await process.StandardOutput.BaseStream.CopyToAsync(output, ct);
        await process.WaitForExitAsync(ct);
        Check(process.ExitCode == 0, "synthetic performance fixture encoding: " + await errors);
        return output.ToArray();
    }

    private static async Task MeasureAsync(string ffmpeg, byte[] sample, int width, int height, int expected, bool hdr, string mode, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        int frames = 0;
        double first = 0;
        string actual = "Software HEVC";
        void Record() { if (Interlocked.Increment(ref frames) == 1) first = clock.Elapsed.TotalMilliseconds; }
        double cpu;
        if (mode == "previous")
        {
            string[] output = hdr
                ? ["-vf", $"scale={width}:{height}:flags=fast_bilinear", "-fps_mode", "passthrough", "-c:v", "rawvideo", "-threads:v", "1", "-pix_fmt", "p010le", "-flush_packets", "1", "-f", "rawvideo", "pipe:1"]
                : ["-vf", "scale=w='min(4096,iw)':h='min(4096,ih)':force_original_aspect_ratio=decrease:force_divisible_by=2", "-c:v", "mjpeg", "-q:v", "3", "-pix_fmt", "yuvj420p", "-flush_packets", "1", "-f", "image2pipe", "pipe:1"];
            using var process = Start(ffmpeg, ["-hide_banner", "-loglevel", "error", "-nostdin", "-threads", "2", "-flags", "low_delay", "-probesize", "2048", "-analyzeduration", "0", "-f", "hevc", "-i", "pipe:0", "-an", .. output]);
            using var children = new ChildProcessJob(); children.Add(process);
            using var kill = ct.Register(() => { if (!process.HasExited) process.Kill(true); });
            var errors = process.StandardError.ReadToEndAsync(ct);
            var reading = hdr ? ReadRawAsync(process.StandardOutput.BaseStream, width * height * 3, Record, ct) : ReadJpegAsync(process.StandardOutput.BaseStream, Record, ct);
            await process.StandardInput.BaseStream.WriteAsync(sample, ct);
            process.StandardInput.Close();
            await reading;
            await process.WaitForExitAsync(ct);
            Check(process.ExitCode == 0, "previous decoder benchmark: " + await errors);
            cpu = process.TotalProcessorTime.TotalMilliseconds;
        }
        else
        {
            await using var decoder = new HevcViewerDecoder(ffmpeg, frame => { using (frame) { actual = frame.DecodeMode; Record(); } }, ct, hdr ? new(width, height, 0) : null, mode == "automatic");
            await decoder.WriteAsync(sample, ct);
            decoder.CompleteInput();
            try { await decoder.Completion; }
            catch (EndOfStreamException) { }
            cpu = decoder.ProcessorTime.TotalMilliseconds;
        }
        Check(frames == expected, "benchmark retains every complete frame");
        Console.WriteLine($"PROFILE {width}x{height} {(hdr ? "HDR" : "SDR")} {mode}: {frames / clock.Elapsed.TotalSeconds:0.0} fps, first {first:0} ms, CPU {cpu / frames:0.00} ms/frame, {actual}");
    }

    private static async Task VerifyBgraRowsAsync(string ffmpeg, byte[] sample, CancellationToken ct)
    {
        const int width = 1280, height = 720, stride = width * 4;
        byte[] bitmap = await DecodeAsync(null);
        byte[] raw = await DecodeAsync(new(width, height, TopDown: true));
        for (int row = 0; row < height; row++)
            Check(raw.AsSpan(row * stride, stride).SequenceEqual(bitmap.AsSpan((height - 1 - row) * stride, stride)),
                "top-down SDR output preserves each displayed BGRA pixel");
        Console.WriteLine("PASS full-frame pixel and orientation comparison for raw SDR and bitmap fallback.");

        async Task<byte[]> DecodeAsync(BgraVideoFormat? format)
        {
            var first = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var decoder = new HevcViewerDecoder(ffmpeg, frame =>
            {
                using (frame)
                {
                    Check(frame.Bgra?.TopDown == (format is not null), "SDR row order is explicit");
                    first.TrySetResult(frame.Data.AsSpan(0, height * stride).ToArray());
                }
            }, ct, null, hardwareAcceleration: false, rawBgra: format);
            await decoder.WriteAsync(sample, ct);
            await (await Task.WhenAny(first.Task, decoder.Completion).WaitAsync(TimeSpan.FromSeconds(8), ct));
            return await first.Task.WaitAsync(ct);
        }
    }

    private static async Task ReadRawAsync(Stream input, int size, Action frame, CancellationToken ct)
    {
        var buffer = new byte[size];
        while (true) { try { await input.ReadExactlyAsync(buffer, ct); } catch (EndOfStreamException) { return; } frame(); }
    }

    private static async Task ReadJpegAsync(Stream input, Action frame, CancellationToken ct)
    {
        try { await HevcViewerDecoder.ReadFramesAsync(input, _ => frame(), ct); }
        catch (IOException error) when (error.Message.Contains("closed unexpectedly", StringComparison.Ordinal)) { }
    }

    private static Process Start(string ffmpeg, IEnumerable<string> args)
    {
        var info = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new IOException("Could not start FFmpeg.");
    }
}
