using Sill.Windows.Video;

namespace Sill.Windows.Protocol;

// Optional Windows extension. Protocol 1 peers without it keep the upstream HEVC framing.
internal sealed record VideoPeerCapabilities(int Version = 1, string[]? Codecs = null,
    int[]? BitDepths = null, bool Chroma444 = false, string PreferredCodec = "auto",
    int PreferredBitDepth = 8, bool PreferChroma444 = false, byte? SupportedFormatMask = null)
{
    internal bool Supports(string codec) => Version == 1 && (SupportedFormatMask is { } mask
        ? (mask & (codec == "av1" ? 0xf0 : codec == "hevc" ? 0x0f : 0)) != 0 : Codecs?.Contains(codec, StringComparer.Ordinal) == true);
    internal bool SupportsDepth(int depth) => Version == 1 && (SupportedFormatMask is { } mask
        ? (mask & (depth == 10 ? 0xaa : depth == 8 ? 0x55 : 0)) != 0 : BitDepths?.Contains(depth) == true);
    internal bool Supports444 => Version == 1 && (SupportedFormatMask is { } mask ? (mask & 0xcc) != 0 : Chroma444);
    internal bool Supports(NegotiatedVideo format) => Version == 1 && (SupportedFormatMask is { } mask
        ? (mask & format.Bit) != 0 : Supports(format.Codec == VideoCodec.Av1 ? "av1" : "hevc") &&
          SupportsDepth(format.BitDepth) && (!format.Chroma444 || Chroma444));
}

internal readonly record struct NegotiatedVideo(VideoCodec Codec, int BitDepth, bool Chroma444)
{
    // Low nibble is HEVC, high nibble is AV1. Each nibble holds 420/8,
    // 420/10, 444/8 and 444/10 in that order.
    internal int Bit => 1 << ((Codec == VideoCodec.Av1 ? 4 : 0) + (Chroma444 ? 2 : 0) + (BitDepth == 10 ? 1 : 0));
    internal static NegotiatedVideo Select(StreamSettings settings, IEnumerable<VideoPeerCapabilities?> capabilities,
        bool hdr, bool allowExperimental = true, VideoFormatSupport? host = null, bool basicColorOnly = false)
    {
        var peers = capabilities.ToArray();
        bool extension = peers.Length > 0 && peers.All(peer => peer?.Supports("hevc") == true);
        if (hdr) return new(VideoCodec.Hevc, 10, false);
        if (!extension) return new(VideoCodec.Hevc, 8, false);
        bool av1 = allowExperimental && (settings.VideoCodec == "av1" || settings.VideoCodec == "auto" &&
            peers.All(peer => peer!.PreferredCodec == "av1")) && peers.All(peer => peer!.Supports("av1"));
        bool ten = !basicColorOnly && (settings.VideoBitDepth == 10 || peers.All(peer => peer!.PreferredBitDepth == 10));
        bool full = !basicColorOnly && (settings.Chroma444 || peers.All(peer => peer!.PreferChroma444));
        for (int color = 3; color >= 0; color--)
        {
            bool chroma = (color & 2) != 0, highDepth = (color & 1) != 0;
            if ((chroma && !full) || (highDepth && !ten)) continue;
            for (int codec = av1 ? 1 : 0; codec >= 0; codec--)
            {
                var format = new NegotiatedVideo(codec == 1 ? VideoCodec.Av1 : VideoCodec.Hevc, highDepth ? 10 : 8, chroma);
                if ((host is null || host.Supports(format)) && peers.All(peer => peer!.Supports(format))) return format;
            }
        }
        return new(VideoCodec.Hevc, 8, false);
    }
}
