using System.Runtime.InteropServices;
using System.Buffers.Binary;
using NAudio.Wave;
using Sill.Windows.Protocol;

namespace Sill.Windows.Audio;

internal sealed class ViewerAudioPlayback : IDisposable
{
    private readonly IViewerAudioEndpoints endpoints;
    private readonly string? selectedId;
    private readonly TimeProvider clock;
    private BufferedWaveProvider buffer = CreateBuffer(AudioPcmLayout.Stereo);
    private IViewerAudioOutput? output;
    private IViewerAudioEndpoint? endpoint;
    private readonly short[] samples = new short[3840];
    private readonly short[] converted = new short[3840];
    private readonly byte[] bytes = new byte[7680];
    private AudioPcmLayout playbackLayout = AudioPcmLayout.Stereo;
    private FdkAacDecoder? decoder;
    private AudioFormat? format;
    private uint? next;
    private int priming;
    private const int FadeFrames = 240; // 5 ms at 48 kHz
    private int fadeRemaining;
    private bool muted, disposed, checkedEndpoint;
    private long lastEndpointCheck;

    private ViewerAudioPlayback(string? selectedId, IViewerAudioEndpoints endpoints, TimeProvider clock)
        => (this.selectedId, this.endpoints, this.clock) = (selectedId, endpoints, clock);

    internal int MaximumChannels => endpoint?.Layout.Channels ?? 2;

    private static BufferedWaveProvider CreateBuffer(AudioPcmLayout layout) =>
        new(layout.CreateWaveFormat(), TimeSpan.FromMilliseconds(150));

    private AudioPcmLayout StreamLayout => format is { Codec: AudioCodec.Pcm16, Channels: > 2 }
        ? new(format.Channels.Value, format.ChannelMask!.Value) : AudioPcmLayout.Stereo;

    private AudioPcmLayout OutputLayout => StreamLayout.Channels <= (endpoint?.Layout.Channels ?? 2)
        ? StreamLayout : AudioPcmLayout.Stereo;

    // A missing output remains recoverable. Explicit selections always reopen the
    // same endpoint; only Windows default mode follows a new default endpoint.
    internal static ViewerAudioPlayback TryCreate(string? endpointId = null) =>
        TryCreate(endpointId, new ViewerAudioEndpoints(), TimeProvider.System);

    internal static ViewerAudioPlayback TryCreate(string? endpointId, IViewerAudioEndpoints endpoints, TimeProvider clock)
    {
        var player = new ViewerAudioPlayback(endpointId, endpoints, clock);
        player.EnsureOutput(force: true);
        return player;
    }

    private void EnsureOutput(bool force = false)
    {
        if (output?.Failed == true) ReleaseOutput();
        // Stream packets drive recovery, avoiding a background timer or COM
        // callback racing playback disposal. Device polling is bounded to 1 Hz.
        if (!force && checkedEndpoint && clock.GetElapsedTime(lastEndpointCheck) < TimeSpan.FromSeconds(1)) return;
        checkedEndpoint = true;
        lastEndpointCheck = clock.GetTimestamp();
        IViewerAudioEndpoint? candidate = null;
        try
        {
            candidate = endpoints.Open(selectedId);
            if (selectedId is not null && !StringComparer.Ordinal.Equals(selectedId, candidate.Id))
                throw new InvalidOperationException("The selected audio output is unavailable.");
            if (output is not null && endpoint?.Id == candidate.Id && endpoint.Layout == candidate.Layout) return;
            ReleaseOutput();
            endpoint = candidate;
            candidate = null;
            ConfigureOutput();
        }
        catch (Exception error) when (IsAudioFailure(error)) { ReleaseOutput(); }
        finally { candidate?.Dispose(); }
    }

    private void ConfigureOutput()
    {
        ReleasePlayback();
        if (endpoint is null) return;
        playbackLayout = OutputLayout;
        buffer = CreateBuffer(playbackLayout);
        try { output = endpoint.CreateOutput(buffer); }
        catch (Exception error) when (playbackLayout.Channels > 2 && IsAudioFailure(error))
        {
            // The shared engine may reject a surround mask even when its mix
            // has enough channels. Retry stereo on the selected endpoint.
            playbackLayout = AudioPcmLayout.Stereo;
            buffer = CreateBuffer(playbackLayout);
            output = endpoint.CreateOutput(buffer);
        }
    }

    internal void Receive(byte[] payload, bool silence)
    {
        if (disposed || AudioMessage.Parse(payload) is not { } message) return;
        try
        {
            if (message.Format is { } announced)
            {
                // A transport handover can announce the same epoch again.
                if (format is not null && format == (announced with { Cookie = format.Cookie }) &&
                    format.Cookie.AsSpan().SequenceEqual(announced.Cookie)) return;
                Clear();
                if (FdkAacDecoder.ValidFormat(announced) || AudioCodec.ValidPcm(announced))
                {
                    format = announced;
                    EnsureOutput();
                    if (output is not null && playbackLayout != OutputLayout) ConfigureOutput();
                }
                return;
            }
            if (message.Packets is not { } group || format is null || format.Epoch != group.Epoch) return;
            EnsureOutput();
            if (silence || AudioCaptureGuard.IsCaptured(endpoint?.Id))
            {
                if (!muted) { ResetDecoder(); buffer.ClearBuffer(); muted = true; }
                return;
            }
            muted = false;
            if (output is null) return;
            // A retransmission can overlap the previous group, including across UInt32 wrap.
            int overlap = next.HasValue ? Math.Max(0, unchecked((int)(next.Value - group.Sequence))) : 0;
            if (overlap >= group.Packets.Length) return;
            bool start = group.SegmentStart && overlap == 0;
            int frames = format.FramesPerPacket!.Value;
            if (start || next != unchecked(group.Sequence + (uint)overlap) || (format.Codec == AudioCodec.AacEld && decoder is null))
            {
                ResetDecoder();
                decoder = format.Codec == AudioCodec.AacEld ? new FdkAacDecoder(format) : null;
                buffer.ClearBuffer();
                // A late join lacks the previous AAC packet's overlap samples.
                // Decode one packet to rebuild that history before playing.
                priming = start ? format.PrimingFrames ?? 0 : decoder is null ? 0 : frames;
                fadeRemaining = decoder is null ? 0 : FadeFrames;
            }
            var streamLayout = StreamLayout;
            foreach (byte[] packet in group.Packets.AsSpan(overlap))
            {
                bool decoded = format.Codec == AudioCodec.Pcm16 ? DecodePcm(format, packet, samples.AsSpan(0, frames * streamLayout.Channels)) :
                    decoder!.Decode(packet, samples.AsSpan(0, frames * 2), frames);
                if (!decoded) { buffer.ClearBuffer(); next = null; return; }
                int skip = Math.Min(frames, priming);
                priming -= skip;
                int length = (frames - skip) * playbackLayout.Channels * 2;
                if (length == 0) continue;
                for (int frame = skip; frame < frames && fadeRemaining > 0; frame++, fadeRemaining--)
                {
                    int gain = FadeFrames - fadeRemaining;
                    samples[frame * 2] = (short)(samples[frame * 2] * gain / FadeFrames);
                    samples[frame * 2 + 1] = (short)(samples[frame * 2 + 1] * gain / FadeFrames);
                }
                if (streamLayout != playbackLayout)
                {
                    AudioPcmLayout.Convert(samples.AsSpan(0, frames * streamLayout.Channels), streamLayout, playbackLayout,
                        converted.AsSpan(0, frames * playbackLayout.Channels));
                    Buffer.BlockCopy(converted, skip * playbackLayout.Channels * 2, bytes, 0, length);
                }
                else Buffer.BlockCopy(samples, skip * playbackLayout.Channels * 2, bytes, 0, length);
                if (buffer.BufferedBytes + length > buffer.BufferLength) buffer.ClearBuffer();
                buffer.AddSamples(bytes, 0, length);
            }
            next = unchecked(group.Sequence + (uint)group.Packets.Length);
            if (buffer.BufferedBytes > 0 && output.PlaybackState == PlaybackState.Stopped) output.Play();
        }
        catch (InvalidDataException) { Clear(); }
        catch (Exception error) when (IsAudioFailure(error)) { ReleaseOutput(); }
    }

    internal static bool DecodePcm(AudioFormat format, ReadOnlySpan<byte> packet, Span<short> output)
    {
        if (!AudioCodec.ValidPcm(format) || output.Length != 480 * Math.Max(2, format.Channels!.Value) || packet.Length != 480 * format.Channels * 2) return false;
        if (format.Channels > 1)
        {
            for (int sample = 0; sample < output.Length; sample++) output[sample] = BinaryPrimitives.ReadInt16LittleEndian(packet[(sample * 2)..]);
            return true;
        }
        for (int frame = 0; frame < 480; frame++)
        {
            output[frame * 2] = output[frame * 2 + 1] = BinaryPrimitives.ReadInt16LittleEndian(packet[(frame * 2)..]);
        }
        return true;
    }

    private void ResetDecoder()
    {
        decoder?.Dispose();
        decoder = null;
        next = null;
        priming = 0;
    }

    internal void Clear()
    {
        ResetDecoder();
        format = null;
        buffer.ClearBuffer();
    }

    private void ReleasePlayback()
    {
        ResetDecoder();
        buffer.ClearBuffer();
        var previous = output;
        output = null;
        if (previous is null) return;
        try { previous.Stop(); }
        catch (Exception error) when (IsAudioFailure(error)) { }
        try { previous.Dispose(); }
        catch (Exception error) when (IsAudioFailure(error)) { }
    }

    private void ReleaseOutput()
    {
        ReleasePlayback();
        var previous = endpoint;
        endpoint = null;
        try { previous?.Dispose(); }
        catch (Exception error) when (IsAudioFailure(error)) { }
    }

    internal static bool IsAudioFailure(Exception error) => error is COMException or InvalidOperationException or ArgumentException or
        NAudio.MmException or DllNotFoundException or BadImageFormatException or EntryPointNotFoundException;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Clear();
        ReleaseOutput();
    }
}
