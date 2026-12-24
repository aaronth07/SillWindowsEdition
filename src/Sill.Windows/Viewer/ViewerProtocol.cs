using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sill.Windows.Protocol;

namespace Sill.Windows.Viewer;

internal sealed record RemoteWindow(uint Id, string Title, string AppName, string? BundleID = null,
    int Width = 0, int Height = 0);
internal sealed record RemoteCatalog(string MacName, RemoteWindow[] Windows, bool? Locked, int? DesktopDisplays,
    JsonElement Active, int? DesktopDisplay = null, string[]? DesktopDisplayNames = null, int? DesktopVirtual = null,
    string? HostVersion = null, int? Protocol = null, int? Gestures = null, int? Clipboard = null,
    int? KeyRepeat = null, bool? OffConsole = null, bool? OffConsoleView = null,
    VideoPeerCapabilities? VideoCapabilities = null, uint? FocusedWindowID = null,
    int? Files = null, int? FilesDrag = null, string? HostPlatform = null, string[]? SillMacFeatures = null,
    int? Pencil = null, int? Recordings = null)
{
    [JsonIgnore] public MacCompatibilityState? EffectiveMacFeatures { get; init; }
    [JsonIgnore] internal bool OpenConnection { get; init; }
    internal bool AllowsInput => Locked != true && OffConsole != true;

    // Desktop selection carries no monitor ID. After a reconnect, never guess
    // which screen the viewer previously chose, or reuse another app's window ID.
    internal SourceChoice? ResumeAfterReconnect(RemoteCatalog previous)
    {
        if (!AllowsInput || !previous.AllowsInput ||
            SourceChoice.Parse(Active)?.Kind != SourceKind.None || SourceChoice.Parse(previous.Active) is not { } source)
            return null;
        if (source.Kind == SourceKind.Desktop)
            return DesktopDisplays == 1 && previous.DesktopDisplays == 1 && DesktopVirtual == previous.DesktopVirtual &&
                DesktopDisplayNames is [var current] && !string.IsNullOrWhiteSpace(current) &&
                previous.DesktopDisplayNames is [var last] && last == current ? source : null;
        if (source.Kind != SourceKind.Window) return null;
        var old = previous.Windows.FirstOrDefault(w => w.Id == source.Id);
        return old is not null && Windows.Any(w => w.Id == old.Id && w.BundleID == old.BundleID &&
            w.AppName == old.AppName && w.Title == old.Title) ? source : null;
    }

    internal bool IsValid => MacName is not null && Windows is not null && Windows.All(window =>
        window is not null && window.Id != 0 && window.Title is not null && window.AppName is not null) &&
        SourceChoice.Parse(Active) is not null && MacCompatibility.ValidFeatures(SillMacFeatures);
}

internal sealed record RemoteApp(string Name, string BundleID);
internal sealed record RemoteStreamSettings(int MaxFPS, int Bitrate, double CaptureScale, bool PrioritizeSpeed,
    bool VirtualDisplay, bool? DirectWireless = null, bool? SendAudio = null, bool? VirtualDesktop = null,
    bool? VirtualDesktopApps = null, bool? ChromaBoost = null, bool? ShareClipboard = null,
    string VideoCodec = "auto", int VideoBitDepth = 8, bool Chroma444 = false,
    string AudioCodec = "auto", int AudioChannels = 2);
internal sealed record RemoteRunningStream(int Width, int Height, int Fps, int Mbps, bool OnVirtualDisplay,
    bool Hdr = false, string? Codec = null, int? BitDepth = null, string? Chroma = null, string? Encoder = null)
{
    internal string FormatLabel(VideoPictureInfo? picture)
    {
        string codec = picture?.Codec ?? (Codec?.StartsWith("AV1", StringComparison.OrdinalIgnoreCase) == true ? "AV1" : "HEVC");
        int? depth = picture?.BitDepth ?? BitDepth;
        string? chroma = picture is { } actual ? actual.Chroma444 ? "4:4:4" : "4:2:0" : Chroma;
        return codec + (depth is 8 or 10 ? $" {depth}-bit" : "") + (chroma is "4:4:4" or "4:2:0" ? $" {chroma}" : "");
    }
}
internal sealed record RemoteHostSettings(RemoteStreamSettings Settings, bool Persistent,
    bool VirtualDisplayAvailable, bool SoftwareEncoder, RemoteRunningStream? Stream = null,
    long? Answering = null, string? VirtualDisplayNote = null, string? AudioNote = null,
    bool? SessionPaired = null, JsonElement? Away = null, JsonElement? Link = null,
    JsonElement? VirtualDesktopState = null, int[]? SupportedMaxFPS = null, int[]? SupportedBitrates = null,
    double[]? SupportedCaptureScales = null, bool? VirtualDesktopAvailable = null, bool? AudioAvailable = null,
    VideoPeerCapabilities? VideoCapabilities = null);
internal sealed record RemoteMenuItem(string? Id = null, string? Title = null, bool? Separator = null,
    bool? Enabled = null, string? Mark = null, string? Key = null, bool? Submenu = null);
internal sealed record RemoteMenu(long? Version = null, string? App = null, string? BundleID = null,
    RemoteMenuItem[]? Menus = null, long? Answering = null, string? Menu = null,
    RemoteMenuItem[]? Items = null, int? More = null, bool? Pressed = null, bool? Stale = null, string? Note = null);
internal sealed record RemoteClipboard(string? Text = null, bool? Stop = null, byte[]? Image = null, int? Accepts = null);
internal sealed record RemotePointer(double? X = null, double? Y = null, bool? Inside = null, long? Seen = null,
    uint? WindowID = null, string? TitlebarHit = null)
{
    internal long ReceivedAt { get; } = Environment.TickCount64;
}
internal sealed record RemoteGoodbye(string? Reason = null, string? Message = null, bool? Reconnect = null);
internal sealed record RemoteImage(string Id, byte[] Image);
internal sealed record RemoteCursor(double HotspotX, double HotspotY, double Width, double Height, byte[] Image);
internal sealed record ViewerViewportRoom(double Width, double Height);
internal sealed record ViewerViewportScreen(int PixelWidth, int PixelHeight, double Scale, bool Phone = false, int? Hz = null);
internal sealed record ViewerViewport(double Width, double Height, int Fps = 60, bool LocalCursor = false,
    double? Scale = null, ViewerViewportRoom? Room = null, ViewerViewportScreen? Screen = null, bool? TitlebarHitTest = null);

// Callbacks run on the session tasks. UI callers marshal updates onto their UI thread.
internal sealed record ViewerCallbacks(Action<RemoteHostSettings>? Settings = null, Action<RemoteApp[]>? Apps = null,
    Action<RemoteMenu>? Menu = null, Action<RemoteClipboard>? Clipboard = null,
    Action<RemotePointer>? Pointer = null, Action<RemoteGoodbye>? Goodbye = null, Action<double>? Pong = null,
    Action<RemoteImage>? Thumbnail = null, Action<RemoteImage>? AppIcon = null,
    Action<RemoteCursor>? Cursor = null, Action<byte[]>? PongPayload = null, Action<bool>? RemoteRoute = null,
    Action? SendingInput = null);

internal static class ViewerCommands
{
    internal static WireMessage SelectSource(SourceChoice source) => Json(MessageKind.SelectSource, source.ToWire());
    internal static WireMessage NextDisplay(int? number = null) => number is null
        ? new(MessageKind.NextDisplay, 0, false, []) : Json(MessageKind.NextDisplay, new { number });
    internal static WireMessage Keyframe() => new(MessageKind.KeyframeRequest, 0, false, []);
    internal static WireMessage RecordingNotice(bool active, int fps, int rttMs) =>
        Json(MessageKind.ClientStats, new { fps, frameAgeMs = -1, rttMs, device = "Sill for Windows", recording = active });
    internal static WireMessage Viewport(ViewerViewport viewport)
    {
        if (viewport.Width is < 1 or > 16384 || viewport.Height is < 1 or > 16384 ||
            !double.IsFinite(viewport.Width) || !double.IsFinite(viewport.Height) ||
            viewport.Scale is < 0.25 or > 4 || viewport.Scale is { } scale && !double.IsFinite(scale) || viewport.Fps is < 1 or > 240)
            throw new ArgumentOutOfRangeException(nameof(viewport));
        if (viewport.Room is { } room && (!double.IsFinite(room.Width) || !double.IsFinite(room.Height) ||
            room.Width is < 1 or > 16384 || room.Height is < 1 or > 16384))
            throw new ArgumentOutOfRangeException(nameof(viewport));
        if (viewport.Screen is { } screen && (screen.PixelWidth is < 1 or > 32768 || screen.PixelHeight is < 1 or > 32768 ||
            !double.IsFinite(screen.Scale) || screen.Scale is < 1 or > 4))
            viewport = viewport with { Screen = null };
        else if (viewport.Screen is { Hz: < 24 or > 1000 } invalid)
            viewport = viewport with { Screen = invalid with { Hz = null } };
        return Json(MessageKind.Viewport, viewport);
    }
    internal static WireMessage LaunchApp(string bundleID) => Json(MessageKind.LaunchApp, new { bundleID });
    internal static WireMessage Window(uint id, string action)
    {
        if (id == 0 || action is not ("close" or "minimize" or "fullScreen"))
            throw new ArgumentException("Choose a window and a supported window action.");
        return Json(MessageKind.WindowCommand, new { id, action });
    }
    internal static WireMessage FetchMenu(long token, long? version = null, string? id = null, string? title = null)
        => Json(MessageKind.FetchMenu, new { token, version, id, title });
    internal static WireMessage PressMenu(long token, long version, string id, string title)
        => Json(MessageKind.PressMenuItem, new { token, version, id, title });
    internal static WireMessage Clipboard(string? text = null, bool? stop = null, byte[]? image = null, int? accepts = null)
    {
        if (text is not null && Encoding.UTF8.GetByteCount(text) > 256 * 1024)
            throw new ArgumentException("Clipboard text exceeds the 256 KB limit.");
        if (image is not null && !Desktop.ClipboardImage.IsImage(image))
            throw new ArgumentException("Choose a PNG or JPEG image up to 8 MB.");
        var payload = Wire.Encode(new { text, stop, image, accepts });
        if (payload.Length > (image is null ? Wire.MaxClientPayload : Wire.MaxClipboardPayload))
            throw new ArgumentException("The clipboard exceeds the message size limit.");
        return new(MessageKind.Clipboard, 0, false, payload);
    }
    internal static WireMessage Pointer(string action, double x, double y)
    {
        if (action is not ("move" or "leftDown" or "leftUp" or "rightDown" or "rightUp"))
            throw new ArgumentException("Choose a supported pointer action.");
        Coordinates(x, y);
        return Json(MessageKind.Input, new { pointer = new { _0 = action, x, y } });
    }
    internal static WireMessage Scroll(double x, double y, double dx, double dy)
    {
        Coordinates(x, y);
        if (!double.IsFinite(dx) || !double.IsFinite(dy)) throw new ArgumentOutOfRangeException(nameof(dx));
        return Json(MessageKind.Input, new { scroll = new { x, y, dx, dy } });
    }
    internal static WireMessage Text(string text) => Json(MessageKind.Input, new { text = new { _0 = text } });
    internal static WireMessage Key(ushort hidUsage, bool down, ulong modifiers = 0)
        => Json(MessageKind.Input, new { key = new { hidUsage, down, modifiers } });
    internal static WireMessage Gesture(string gesture, int fingers = 3)
    {
        if (gesture is not ("swipeUp" or "swipeDown" or "swipeLeft" or "swipeRight" or "pinch" or "spread") || fingers is < 3 or > 4)
            throw new ArgumentException("Choose a supported trackpad gesture.");
        return Json(MessageKind.Gesture, new { gesture, fingers });
    }
    internal static WireMessage ChangeSettings<T>(T changes) => Json(MessageKind.ChangeSettings, changes);
    private static WireMessage Json<T>(MessageKind kind, T value)
    {
        var payload = Wire.Encode(value);
        if (payload.Length > Wire.MaxClientPayload) throw new ArgumentException("The command exceeds the message size limit.");
        return new(kind, 0, false, payload);
    }
    private static void Coordinates(double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || x is < 0 or > 1 || y is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(x));
    }

    internal static RemoteImage? Thumbnail(byte[] payload) => payload.Length > 4
        ? new(BinaryPrimitives.ReadUInt32BigEndian(payload).ToString(System.Globalization.CultureInfo.InvariantCulture), payload[4..]) : null;
    internal static RemoteImage? AppIcon(byte[] payload)
    {
        if (payload.Length < 3) return null;
        int length = BinaryPrimitives.ReadUInt16BigEndian(payload);
        if (length == 0 || length >= payload.Length - 2) return null;
        try { return new(new UTF8Encoding(false, true).GetString(payload, 2, length), payload[(2 + length)..]); }
        catch (DecoderFallbackException) { return null; }
    }
    internal static RemoteCursor? Cursor(byte[] payload)
    {
        if (payload.Length <= 16) return null;
        float x = BinaryPrimitives.ReadSingleBigEndian(payload);
        float y = BinaryPrimitives.ReadSingleBigEndian(payload.AsSpan(4));
        float width = BinaryPrimitives.ReadSingleBigEndian(payload.AsSpan(8));
        float height = BinaryPrimitives.ReadSingleBigEndian(payload.AsSpan(12));
        return float.IsFinite(x) && float.IsFinite(y) && width is > 0 and <= 4096 && height is > 0 and <= 4096
            ? new(x, y, width, height, payload[16..]) : null;
    }
}
