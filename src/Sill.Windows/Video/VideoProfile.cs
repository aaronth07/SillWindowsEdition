using Sill.Windows.Desktop;

namespace Sill.Windows.Video;

public enum VideoDynamicRange { Sdr, Hlg }
public enum VideoCodec { Hevc, Av1 }
public enum CaptureTargetKind { Synthetic, Window, Monitor, VirtualMonitor }

public sealed record CaptureTarget(CaptureTargetKind Kind, nint NativeId = 0, uint ExpectedProcessId = 0)
{
    internal void ValidateWindow()
    {
        if (Kind != CaptureTargetKind.Window) return;
        if (NativeId == 0 || !Native.IsWindow(NativeId) || !Native.IsWindowVisible(NativeId) ||
            Native.IsIconic(NativeId) || Native.IsCloaked(NativeId))
            throw new InvalidOperationException("The selected window is unavailable or minimized.");
        if (Native.GetWindowThreadProcessId(NativeId, out uint owner) == 0 ||
            (ExpectedProcessId != 0 && owner != ExpectedProcessId))
            throw new InvalidOperationException("The selected window changed owner.");
    }
}

public sealed record VideoProfile(int Width = 1280, int Height = 720, int Fps = 30, int Bitrate = 6_000_000,
    VideoDynamicRange DynamicRange = VideoDynamicRange.Sdr, bool PrioritizeSpeed = true,
    VideoCodec Codec = VideoCodec.Hevc, int BitDepth = 8, bool Chroma444 = false)
{
    public int EffectiveBitDepth => DynamicRange == VideoDynamicRange.Hlg ? 10 : BitDepth;
    public void Validate()
    {
        if (Width < 64 || Height < 64 || Width > 4096 || Height > 4096 || (Width & 1) != 0 || (Height & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(Width), "Video dimensions must be even and between 64 and 4096 pixels.");
        if (Fps is < 1 or > 120) throw new ArgumentOutOfRangeException(nameof(Fps));
        if (Bitrate is < 100_000 or > 300_000_000) throw new ArgumentOutOfRangeException(nameof(Bitrate));
        if (!Enum.IsDefined(DynamicRange)) throw new NotSupportedException("The requested video dynamic range is unsupported.");
        if (!Enum.IsDefined(Codec) || BitDepth is not (8 or 10)) throw new NotSupportedException("The requested video codec or bit depth is unsupported.");
        if (Codec == VideoCodec.Av1 && DynamicRange != VideoDynamicRange.Sdr)
            throw new NotSupportedException("Experimental AV1 supports SDR streams.");
        if (Chroma444 && DynamicRange == VideoDynamicRange.Hlg)
            throw new NotSupportedException("HLG streams require 4:2:0 chroma.");
    }
}

public sealed record EncodedVideoFrame(byte[] Payload, bool IsKeyframe, double Timestamp, byte[]? ParameterSets);

public sealed record VideoCapabilities(bool Available, string Version, bool SoftwareHevc, string Diagnostic);
