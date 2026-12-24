using NAudio.CoreAudioApi;

namespace Sill.Windows.Audio;

internal sealed record AudioEndpointChoice(string? Id, string Name);

internal static class AudioEndpoints
{
    internal static bool ValidId(string? id) => id is { Length: > 0 and <= 1024 } && !id.Contains('\0');
    internal static List<AudioEndpointChoice> Playback(string? selected, bool capture = false)
    {
        var choices = new List<AudioEndpointChoice> { new(null, capture ? "All outputs (exclude Sill)" : "Windows default") };
        try
        {
            using var devices = new MMDeviceEnumerator();
            foreach (var device in devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                using (device) choices.Add(new(device.ID, device.FriendlyName));
        }
        catch (Exception error) when (ViewerAudioPlayback.IsAudioFailure(error)) { }
        if (selected is not null && choices.All(device => device.Id != selected))
            choices.Add(new(selected, "Unavailable device (audio paused)"));
        return choices;
    }
}
