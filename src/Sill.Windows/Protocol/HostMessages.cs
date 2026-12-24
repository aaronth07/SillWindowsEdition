using System.Text.Json;

namespace Sill.Windows.Protocol;

internal enum SourceKind { None, Window, Desktop }

internal readonly record struct SourceChoice(SourceKind Kind, uint Id = 0)
{
    internal object ToWire() => Kind switch
    {
        SourceKind.Window => new { window = new { _0 = Id } },
        SourceKind.Desktop => new { desktop = new { } },
        _ => new { none = new { } }
    };

    internal static SourceChoice? Parse(byte[] payload) => Parse(Wire.Decode<JsonElement>(payload));

    internal static SourceChoice? Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1)
            return null;
        var member = root.EnumerateObject().First();
        if (member.Value.ValueKind != JsonValueKind.Object)
            return null;
        return member.Name switch
        {
            "window" when member.Value.TryGetProperty("_0", out var number) &&
                number.ValueKind == JsonValueKind.Number && number.TryGetUInt32(out var id) && id != 0
                => new(SourceKind.Window, id),
            "desktop" => new(SourceKind.Desktop),
            "none" => new(SourceKind.None),
            _ => null
        };
    }
}

internal sealed record DeviceHello(int? Protocol, string[]? Audio,
    [property: System.Text.Json.Serialization.JsonPropertyName("videoHDR")] string? VideoHdr = null,
    VideoPeerCapabilities? VideoCapabilities = null, int? AudioChannels = null, int? Files = null, string? Device = null)
{
    internal bool SupportsHlg => VideoHdr == "hevc-main10-hlg";
}
internal sealed record WindowCommand(uint Id, string? Action);
internal sealed record DisplayRequest(int? Number);
internal sealed record MenuRequest(long? Version, string? Id, string? Title, long? Token);
internal sealed record AppRequest(string? BundleID);
internal sealed record ClipboardMessage(string? Text = null, bool? Stop = null, byte[]? Image = null, int? Accepts = null);
internal sealed record ViewportRoom(double Width, double Height);
internal sealed record Viewport(double Width, double Height, double? Scale, int? Fps, ViewportRoom? Room = null)
{
    internal bool IsValid => Width is >= 1 and <= 16384 && Height is >= 1 and <= 16384 &&
        (Scale is null or >= 0.25 and <= 4) &&
        (Room is null or { Width: >= 1 and <= 16384, Height: >= 1 and <= 16384 });
}

internal sealed record InputPointer(string? _0, double? X, double? Y);
internal sealed record InputScroll(double? X, double? Y, double? Dx, double? Dy);
internal sealed record InputText(string? _0);
internal sealed record TrackpadGesture(string? Gesture, int? Fingers);
internal sealed record InputKey(ushort? HidUsage, bool? Down, ulong? Modifiers);

internal sealed record SettingsChange(long? Token, int? MaxFPS, int? Bitrate, double? CaptureScale, bool? PrioritizeSpeed,
    bool? SendAudio = null, bool? VirtualDesktop = null, bool? VirtualDisplay = null,
    string? VideoCodec = null, int? VideoBitDepth = null, bool? Chroma444 = null,
    string? AudioCodec = null, int? AudioChannels = null, bool? VirtualDesktopApps = null);

internal sealed record StreamSettings(int MaxFPS = 60, int Bitrate = 8_000_000, double CaptureScale = 1,
    bool PrioritizeSpeed = true, bool VirtualDisplay = false, bool SendAudio = false, bool VirtualDesktop = false,
    string VideoCodec = "auto", int VideoBitDepth = 8, bool Chroma444 = false,
    string AudioCodec = "auto", int AudioChannels = 2, bool VirtualDesktopApps = true)
{
    internal StreamSettings Apply(SettingsChange changes) => this with
    {
        MaxFPS = changes.MaxFPS is 60 or 120 ? changes.MaxFPS.Value : MaxFPS,
        Bitrate = changes.Bitrate is 4_000_000 or 8_000_000 or 15_000_000 or 25_000_000 or
            40_000_000 or 80_000_000 or 150_000_000 ? changes.Bitrate.Value : Bitrate,
        CaptureScale = changes.CaptureScale is 1 or 2 ? changes.CaptureScale.Value : CaptureScale,
        PrioritizeSpeed = changes.PrioritizeSpeed ?? PrioritizeSpeed,
        SendAudio = changes.SendAudio ?? SendAudio,
        VirtualDesktop = changes.VirtualDesktop ?? VirtualDesktop,
        VirtualDesktopApps = changes.VirtualDesktopApps ?? VirtualDesktopApps,
        VirtualDisplay = changes.VirtualDisplay ?? VirtualDisplay,
        VideoCodec = changes.VideoCodec is "auto" or "hevc" or "av1" ? changes.VideoCodec : VideoCodec,
        VideoBitDepth = changes.VideoBitDepth is 8 or 10 ? changes.VideoBitDepth.Value : VideoBitDepth,
        Chroma444 = changes.Chroma444 ?? Chroma444,
        AudioCodec = changes.AudioCodec is "auto" or "aac-eld" or "pcm-s16le" ? changes.AudioCodec : AudioCodec,
        AudioChannels = changes.AudioChannels is 1 or 2 or 6 or 8 ? changes.AudioChannels.Value : AudioChannels
    };
}
