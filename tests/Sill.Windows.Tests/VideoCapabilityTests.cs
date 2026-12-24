using Sill.Windows.Protocol;
using Sill.Windows.Video;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class VideoCapabilityTests
{
    internal static async Task RunAsync()
    {
        var requests = new HashSet<(string Encoder, string Pixels)>();
        var full = await VideoFormatSupport.ProbeEncoderFormatsAsync((encoder, pixels, _, _) =>
        {
            requests.Add((encoder, pixels));
            return Task.FromResult(true);
        });
        Check(full is { Hevc10: true, Hevc444: true, Av1: true, SupportedFormatMask: 255 } && requests.Count == 7,
            "all seven optional encoder format combinations are checked");
        foreach (string encoder in new[] { "libx265", "libaom-av1" })
            foreach (string pixels in new[] { "yuv420p10le", "yuv444p", "yuv444p10le" })
                Check(requests.Contains((encoder, pixels)), "advertised depth and chroma combinations have a probe");

        var support = await VideoFormatSupport.ProbeEncoderFormatsAsync((encoder, pixels, _, _) =>
            Task.FromResult(encoder != "libaom-av1" || pixels != "yuv444p"));
        Check(!support.Av1 && support.Hevc10 && support.Hevc444,
            "8-bit AV1 444 failure disables AV1 while preserving HEVC formats");
        var negotiated = NegotiatedVideo.Select(new(VideoCodec: "av1", VideoBitDepth: 10, Chroma444: true),
            [support.ToPeer()], false, support.Av1);
        Check(negotiated == new NegotiatedVideo(VideoCodec.Hevc, 10, true),
            "disabling experimental encoding falls back to compatible HEVC");
        Check(NegotiatedVideo.Select(new(VideoCodec: "av1", VideoBitDepth: 10, Chroma444: true), [support.ToPeer()], false, host: support)
            == new NegotiatedVideo(VideoCodec.Av1, 10, true), "an independent AV1 10-bit probe can succeed when 8-bit 444 fails");

        var limitedHevc = await VideoFormatSupport.ProbeEncoderFormatsAsync((encoder, pixels, _, _) =>
            Task.FromResult(encoder != "libx265" || pixels != "yuv444p"));
        Check(NegotiatedVideo.Select(new(VideoCodec: "av1", VideoBitDepth: 10, Chroma444: true), [limitedHevc.ToPeer()], false) == new NegotiatedVideo(VideoCodec.Av1, 10, true), "AV1 full chroma remains available independently of HEVC full chroma");
        Check(limitedHevc is { Hevc10: true, Hevc444: false, Av1: true },
            "8-bit HEVC 444 failure disables full chroma while preserving 10-bit and AV1 420");
        var limitedDepth = await VideoFormatSupport.ProbeEncoderFormatsAsync((_, pixels, _, _) =>
            Task.FromResult(pixels != "yuv420p10le"));
        Check(limitedDepth is { Hevc10: false, Hevc444: true, Av1: true },
            "8-bit 444 remains available when 10-bit 420 is unavailable");
        foreach (var failed in requests)
        {
            var partial = await VideoFormatSupport.ProbeEncoderFormatsAsync((encoder, pixels, _, _) =>
                Task.FromResult((encoder, pixels) != failed));
            var peer = partial.ToPeer();
            foreach (VideoCodec codec in Enum.GetValues<VideoCodec>())
                foreach (int depth in new[] { 8, 10 })
                    foreach (bool chroma in new[] { false, true })
                    {
                        var proposed = new NegotiatedVideo(codec, depth, chroma);
                        string pixels = $"yuv{(chroma ? "444" : "420")}p{(depth == 10 ? "10le" : "")}";
                        bool available = (codec == VideoCodec.Av1 ? "libaom-av1" : "libx265", pixels) != failed;
                        Check(peer.Supports(proposed) == available && partial.Supports(proposed) == available,
                            "exact format checks agree between host and viewer");
                    }
            foreach (string codec in peer.Codecs!)
                foreach (int depth in peer.BitDepths!)
                    foreach (bool chroma in peer.Chroma444 ? new[] { false, true } : new[] { false })
                    {
                        string encoder = codec == "av1" ? "libaom-av1" : "libx265";
                        string pixels = $"yuv{(chroma ? "444" : "420")}p{(depth == 10 ? "10le" : "")}";
                        Check((encoder, pixels) != failed, "failed format is excluded from every advertised combination");
                    }
        }
        Console.WriteLine("PASS isolated encoder capability and compatible codec fallback fixtures");
    }

    internal static async Task RunFfmpegAsync(string ffmpeg)
    {
        await RunAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var support = await VideoFormatSupport.ProbeAsync(ffmpeg, timeout.Token);
        Check(support.Hevc10 && support.Hevc444, "synthetic exact-format HEVC probes retain 8/10-bit and full chroma support");
        Console.WriteLine($"PASS synthetic exact-format encoder probes: {support}");
    }
}

