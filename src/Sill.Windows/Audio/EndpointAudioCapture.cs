using NAudio.CoreAudioApi;

namespace Sill.Windows.Audio;

internal static class EndpointAudioCapture
{
    internal static MMDevice? TryOpen(string id)
    {
        if (!AudioEndpoints.ValidId(id)) return null;
        try
        {
            using var devices = new MMDeviceEnumerator();
            var device = devices.GetDevice(id);
            if (device.DataFlow == DataFlow.Render && device.State == DeviceState.Active) return device;
            device.Dispose();
        }
        catch (Exception error) when (ViewerAudioPlayback.IsAudioFailure(error)) { }
        return null;
    }

    internal static AudioPcmLayout Layout(MMDevice endpoint)
    {
        using var client = endpoint.AudioClient;
        var layout = AudioPcmLayout.FromWaveFormat(client.MixFormat);
        return layout.Channels > 2 ? layout : AudioPcmLayout.Stereo;
    }

    internal static async Task RunAsync(MMDevice endpoint, Action<short[], double> output, CancellationToken token,
        AudioPcmLayout? layout = null)
    {
        using var guard = AudioCaptureGuard.Acquire(endpoint.ID);
        using var client = endpoint.AudioClient;
        // The shared audio engine converts the endpoint mix to the same 48 kHz
        // stereo PCM as process capture and preserves its QPC timestamps.
        await ProcessAudioCapture.RunClientAsync(client, output, token, layout: layout).ConfigureAwait(false);
    }
}
