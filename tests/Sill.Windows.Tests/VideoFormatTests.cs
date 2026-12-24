using System.Buffers.Binary;
using Sill.Windows.Protocol;
using Sill.Windows.Video;
using Sill.Windows.Viewer;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class VideoFormatTests
{
    internal static void Run()
    {
        SdrPrecisionTests.Run();
        var modern = new VideoPeerCapabilities(Codecs: ["hevc", "av1"], BitDepths: [8, 10], Chroma444: true);
        var settings = new StreamSettings(VideoCodec: "av1", VideoBitDepth: 10, Chroma444: true);
        Check(NegotiatedVideo.Select(settings, [modern], false) == new NegotiatedVideo(VideoCodec.Av1, 10, true), "modern peers negotiate AV1 10-bit 444");
        Check(NegotiatedVideo.Select(settings, [modern, null], false) == new NegotiatedVideo(VideoCodec.Hevc, 8, false), "legacy peer forces upstream HEVC fallback");
        Check(NegotiatedVideo.Select(settings, [modern with { Version = 2 }], false) == new NegotiatedVideo(VideoCodec.Hevc, 8, false), "unknown extension version falls back");
        Check(NegotiatedVideo.Select(settings, [modern], true) == new NegotiatedVideo(VideoCodec.Hevc, 10, false), "HDR uses verified Main10 HLG 420");
        Check(NegotiatedVideo.Select(settings, [modern], false, false).Codec == VideoCodec.Hevc, "missing AV1 encoder falls back to HEVC");
        Check(NegotiatedVideo.Select(settings, [modern with { BitDepths = [8], Chroma444 = false }], false) ==
            new NegotiatedVideo(VideoCodec.Av1, 8, false), "receiver format limits are respected");
        var hello = Wire.Decode<DeviceHello>(ViewerClient.EncodeHello(false, false, modern));
        Check(hello?.VideoCapabilities?.Supports("av1") == true && !hello.SupportsHlg, "optional format capabilities do not claim HDR");
        var applied = new StreamSettings().Apply(new(null, null, null, null, null, VideoCodec: "av1", VideoBitDepth: 10, Chroma444: true));
        Check(applied == settings, "stream settings accept advanced video choices");
        Check(settings.Apply(new(null, null, null, null, null, VideoCodec: "unknown", VideoBitDepth: 12)) == settings, "unsupported settings preserve valid choices");
        byte[] header = new byte[40];
        "SAV1"u8.CopyTo(header); header[4] = 1; header[5] = 10;
        "DKIF"u8.CopyTo(header.AsSpan(8)); "AV01"u8.CopyTo(header.AsSpan(16));
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(14), 32);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(20), 128);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(22), 72);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24), 15);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28), 1);
        Check(Av1Ivf.IsConfiguration(header), "AV1 configuration validates IVF dimensions and time base");
        header[24] = 0;
        Check(!Av1Ivf.IsConfiguration(header), "AV1 configuration rejects zero frame rate");
        Check(!Av1Ivf.IsFrame(new byte[12]), "AV1 rejects empty record");
    }

    internal static async Task RunFfmpegAsync(string ffmpeg)
    {
        await SdrPrecisionTests.RunFfmpegAsync(ffmpeg);
        var startup = System.Diagnostics.Stopwatch.StartNew();
        var receive = await VideoFormatSupport.ProbeDecoderAsync(ffmpeg, CancellationToken.None);
        Console.WriteLine($"Decoder capability lookup: {startup.Elapsed.TotalMilliseconds:F0} ms; {receive}");
        Check(receive.Hevc10 && receive.Hevc444, "decoder-only embedded fixtures check high precision and 444");
        var support = await VideoFormatSupport.ProbeAsync(ffmpeg, CancellationToken.None);
        Check(support.Hevc10 && support.Hevc444, "configured FFmpeg encodes and decodes HEVC10/444");
        foreach (var codec in new[] { VideoCodec.Hevc, VideoCodec.Av1 })
        {
            if (codec == VideoCodec.Av1 && !support.Av1)
            {
                Console.WriteLine("SKIP experimental AV1: the configured FFmpeg failed the synthetic capability probe. HEVC remains available.");
                continue;
            }
            foreach (int depth in new[] { 8, 10 })
                foreach (bool chroma in new[] { false, true })
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    await using var decoder = new ViewerVideoSession(ffmpeg, frame =>
                    {
                        using (frame)
                        {
                            if (frame.Hlg != null || (depth == 10 ? (codec == VideoCodec.Hevc && !chroma ? frame.Sdr10 is not { Width: 128, Height: 72 } : frame.Rgb16 is not { Width: 128, Height: 72 }) : frame.Bgra is not { Width: 128, Height: 72 }))
                                shown.TrySetException(new InvalidDataException("Unexpected SDR decoder output."));
                            else shown.TrySetResult();
                        }
                    }, () => { }, false, timeout.Token, hardwareAcceleration: false, highPrecisionOutput: true);
                    await using var encoder = new FfmpegVideoSource(ffmpeg, new(CaptureTargetKind.Synthetic),
                        new(128, 72, 15, 500_000, Codec: codec, BitDepth: depth, Chroma444: chroma));
                    var streaming = encoder.RunAsync(async (frame, ct) =>
                    {
                        if (frame.ParameterSets != null) Check(await decoder.ConfigureAsync(frame.ParameterSets), "viewer configures selected codec");
                        Check(await decoder.WriteAsync(frame.Payload, frame.IsKeyframe, ct) == true, "viewer accepts selected codec frame");
                    }, timeout.Token);
                    try
                    {
                        var done = await Task.WhenAny(shown.Task, streaming, decoder.Completion).WaitAsync(timeout.Token);
                        await done;
                        await shown.Task.WaitAsync(timeout.Token);
                        Console.WriteLine($"PASS {codec} {depth}-bit {(chroma ? "4:4:4" : "4:2:0")} synthetic encode and software viewer decode");
                    }
                    finally
                    {
                        await timeout.CancelAsync();
                        try { await streaming; } catch (Exception error) when (timeout.IsCancellationRequested && error is OperationCanceledException or IOException) { }
                    }
                }
        }
    }
}
