using System.Security.Cryptography;
using System.Text.Json;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Audio;

namespace Sill.Windows.Host;

internal sealed record HostPreferences(StreamSettings Settings, bool ShareClipboard = false, bool FitSharedWindows = true,
    bool HardwareEncoding = true, string? AudioEndpoint = null, bool ClipboardImages = false, bool ShareFiles = false,
    bool HighResolutionDisplay = false, int PointerSpeed = 10, bool TouchInput = false, bool SeparateDisplays = false)
{
    internal static HostPreferences Default => new(new StreamSettings());

    internal HostPreferences Validated() => this with
    {
        Settings = new StreamSettings().Apply(new(null, Settings.MaxFPS, Settings.Bitrate,
            Settings.CaptureScale, Settings.PrioritizeSpeed, Settings.SendAudio, Settings.VirtualDesktop, Settings.VirtualDisplay,
            Settings.VideoCodec, Settings.VideoBitDepth, Settings.Chroma444, Settings.AudioCodec, Settings.AudioChannels,
            Settings.VirtualDesktopApps)),
        AudioEndpoint = AudioEndpoints.ValidId(AudioEndpoint) ? AudioEndpoint : null,
        PointerSpeed = PointerSpeed is >= 2 and <= 30 ? PointerSpeed : 10
    };
}

/// <summary>Atomic, user-protected preferences. Capture targets and clipboard contents are never saved.</summary>
internal sealed class HostPreferencesStore(string? stateDirectory)
{
    private readonly string? path = stateDirectory is null ? null : Path.Combine(stateDirectory, "sharing.dpapi");
    internal bool Persistent => path is not null && Error is null;
    internal string? Error { get; private set; }

    internal HostPreferences Load()
    {
        if (path is null || !File.Exists(path)) return HostPreferences.Default;
        try
        {
            if (new FileInfo(path).Length > 16_384) throw new InvalidDataException();
            var value = Wire.Decode<HostPreferences>(SecretFile.Read(path));
            if (value?.Settings is null) throw new InvalidDataException();
            return value.Validated();
        }
        catch (Exception error) when (IsStorageError(error))
        {
            Error = "Saved sharing settings could not be read. Default settings are active. Change a setting to save them again.";
            return HostPreferences.Default;
        }
    }

    internal void Save(HostPreferences value)
    {
        if (path is null) return;
        try
        {
            SecretFile.Write(path, Wire.Encode(value.Validated()));
            Error = null;
        }
        catch (Exception error) when (IsStorageError(error))
        {
            Error = "Sharing settings apply until Sill closes. Check that Sill can write its settings, then change a setting to retry.";
        }
    }

    private static bool IsStorageError(Exception error) => error is IOException or UnauthorizedAccessException or
        CryptographicException or JsonException;
}

internal sealed record HostState(StreamSettings Settings, bool ShareClipboard, bool Persistent,
    string? SettingsError, int ConnectedDevices, string? VideoError, RunningHostStream? Stream,
    bool AudioAvailable = false, string? AudioError = null,
    bool VirtualDesktopAvailable = false, string? VirtualDesktopNote = null, bool ClipboardImages = false,
    IReadOnlyList<RecordingDevice>? RecordingDevices = null, IReadOnlyList<RecordingActivity>? RecordingActivity = null);

internal sealed record RecordingDevice(string Name);
internal sealed record RecordingActivity(DateTimeOffset At, string Description);

internal sealed record RunningHostStream(int Width, int Height, int Fps, int Mbps, bool Hdr = false, string Encoder = "",
    string Codec = "HEVC", int BitDepth = 8, string Chroma = "4:2:0")
{
    internal string EncoderName(bool hardwareRequested) => Encoder switch
    {
        "hevc_nvenc" or "av1_nvenc" => "NVIDIA NVENC",
        "hevc_qsv" or "av1_qsv" => "Intel Quick Sync",
        "hevc_amf" or "av1_amf" => "AMD AMF",
        "libx265" or "libaom-av1" => hardwareRequested ? "Software fallback" : "Software",
        _ => Encoder
    };
}

