using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Sill.Windows.Audio;

internal interface IViewerAudioEndpoints
{
    IViewerAudioEndpoint Open(string? selectedId);
}

internal interface IViewerAudioEndpoint : IDisposable
{
    string Id { get; }
    AudioPcmLayout Layout { get; }
    IViewerAudioOutput CreateOutput(IWaveProvider source);
}

internal interface IViewerAudioOutput : IDisposable
{
    bool Failed { get; }
    PlaybackState PlaybackState { get; }
    void Play();
    void Stop();
}

internal sealed class ViewerAudioEndpoints : IViewerAudioEndpoints
{
    public IViewerAudioEndpoint Open(string? selectedId)
    {
        using var devices = new MMDeviceEnumerator();
        var device = selectedId is null ? devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia) : devices.GetDevice(selectedId);
        try
        {
            if (device.DataFlow != DataFlow.Render || device.State != DeviceState.Active)
                throw new InvalidOperationException("The selected audio output is unavailable.");
            return new Endpoint(device, device.ID, EndpointAudioCapture.Layout(device));
        }
        catch { device.Dispose(); throw; }
    }

    private sealed class Endpoint(MMDevice device, string id, AudioPcmLayout layout) : IViewerAudioEndpoint
    {
        public string Id => id;
        public AudioPcmLayout Layout => layout;
        public IViewerAudioOutput CreateOutput(IWaveProvider source) => new Output(device, source);
        public void Dispose() => device.Dispose();
    }

    private sealed class Output : IViewerAudioOutput
    {
        private readonly WasapiOut output;
        private int failed;
        internal Output(MMDevice device, IWaveProvider source)
        {
            output = new WasapiOut(device, AudioClientShareMode.Shared, true, 40);
            try
            {
                output.PlaybackStopped += (_, args) => { if (args.Exception is not null) Interlocked.Exchange(ref failed, 1); };
                output.Init(source);
            }
            catch { output.Dispose(); throw; }
        }
        public bool Failed => Volatile.Read(ref failed) != 0;
        public PlaybackState PlaybackState => output.PlaybackState;
        public void Play() => output.Play();
        public void Stop() => output.Stop();
        public void Dispose() => output.Dispose();
    }
}
