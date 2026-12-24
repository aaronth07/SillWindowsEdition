using Sill.Windows.Protocol;
using System.Diagnostics;

namespace Sill.Windows.Audio;

internal sealed class HostAudioSource(bool synthetic, ushort epoch, int? processId = null, string? appName = null)
{
    internal async Task RunAsync(Action<AudioFormat, AudioPackets, double> output, CancellationToken ct)
    {
        using var encoder = new AudioPacketEncoder(epoch, synthetic ? "test" : processId is not null ? "app" : "desktop", appName, output);
        await RunPcmAsync((samples, timestamp) => encoder.Push(samples, timestamp), ct).ConfigureAwait(false);
    }

    internal async Task RunPcmAsync(Action<short[], double> output, CancellationToken ct, string? endpointId = null,
        AudioPcmLayout? layout = null)
    {
        if (synthetic)
        {
            const int framesPerBlock = 480;
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
            var elapsed = Stopwatch.StartNew();
            long sample = 0;
            double start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
            short[] tone = new short[framesPerBlock * 2];
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                // Skip elapsed blocks after a scheduling delay instead of reporting audio from the future.
                sample = Math.Max(sample, (long)(elapsed.Elapsed.TotalSeconds * 48000) - framesPerBlock);
                double timestamp = start + sample / 48000d;
                for (int i = 0; i < tone.Length; i += 2, sample++)
                    tone[i] = tone[i + 1] = (short)(Math.Sin(sample * (2 * Math.PI * 440 / 48000)) * 1036);
                if (!ct.IsCancellationRequested) output(tone, timestamp);
            }
            return;
        }
        // Endpoint selection applies only to whole-desktop sound. App sharing always
        // retains process-tree isolation, even when an endpoint is configured.
        if (processId is null && endpointId is not null)
        {
            using var endpoint = EndpointAudioCapture.TryOpen(endpointId);
            if (endpoint is not null)
            {
                await EndpointAudioCapture.RunAsync(endpoint, output, ct, layout).ConfigureAwait(false);
                return;
            }
            throw new InvalidOperationException("The selected desktop audio output is unavailable.");
        }
        // Desktop excludes this process tree to prevent playback feedback. A window includes only its app tree.
        await ProcessAudioCapture.RunAsync(processId ?? Environment.ProcessId, (samples, timestamp) =>
        {
            if (!ct.IsCancellationRequested) output(samples, timestamp);
        }, ct, excludeProcess: processId is null).ConfigureAwait(false);
    }
}
