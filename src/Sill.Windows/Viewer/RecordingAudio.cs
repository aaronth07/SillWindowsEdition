using System.Buffers.Binary;
using Sill.Windows.Audio;
using Sill.Windows.Protocol;

namespace Sill.Windows.Viewer;

// The recorder owns this decoder on its worker thread. Playback volume, output
// devices and mute state have no effect on the received recording samples.
internal sealed class RecordingAudio(Action<long, ReadOnlyMemory<byte>> output) : IDisposable
{
    internal const int SampleRate = 48000;
    internal const int BytesPerFrame = 4;
    private readonly short[] decoded = new short[480 * 8];
    private readonly short[] stereo = new short[512 * 2];
    private AudioFormat? format;
    private FdkAacDecoder? decoder;
    private uint? nextSequence;
    private int priming;
    private bool disposed;

    internal long EndFrame { get; private set; }
    internal long DecodedFrames { get; private set; }

    // Timestamps refer to the first encoded sample in the group, relative to
    // the recording part. Gaps remain implicit; the movie writer fills them.
    internal void Receive(byte[] payload, TimeSpan timestamp, TimeSpan? receivedBy = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var message = AudioMessage.Parse(payload) ?? throw new InvalidDataException("Invalid recording audio message.");
        if (message.Format is { } announced)
        {
            if (!AudioCodec.ValidPcm(announced) && !FdkAacDecoder.ValidFormat(announced))
                throw new InvalidDataException("Unsupported recording audio format.");
            Reset();
            format = announced;
            return;
        }
        if (message.Packets is not { } group || format is null || group.Epoch != format.Epoch) return;
        int frames = format.FramesPerPacket!.Value;
        int offset = 0;
        int difference = nextSequence is { } next ? unchecked((int)(group.Sequence - next)) : 0;
        if (difference < 0)
        {
            // This also handles sequence wraparound and duplicate segments.
            long overlap = -(long)difference;
            if (overlap >= group.Packets.Length) return;
            offset = (int)overlap;
        }
        long start = TimestampFrames(timestamp);
        // All samples in a received group are already captured. A fast audio clock or
        // a batched packet must not put its tail beyond the end of the stream.
        if (receivedBy is { } latest)
            start = Math.Min(start, TimestampFrames(latest) - (long)group.Packets.Length * frames);
        start = checked(start + (long)offset * frames);
        // Capture timestamps define elapsed time, including missing packets.
        // Sequence values only identify discontinuity and repeated packets;
        // a corrupt sequence jump must not manufacture hours of silence.
        bool restart = group.SegmentStart && offset == 0 || difference > 0 || nextSequence is null;
        if (restart)
        {
            decoder?.Dispose();
            decoder = format.Codec == AudioCodec.AacEld ? new FdkAacDecoder(format) : null;
            priming = group.SegmentStart && offset == 0 ? format.PrimingFrames ?? 0 : 0;
        }
        for (int index = offset; index < group.Packets.Length; index++)
        {
            var packet = group.Packets[index];
            if (format.Codec == AudioCodec.Pcm16) DecodePcm(packet, format);
            else if (!decoder!.Decode(packet, stereo.AsSpan(0, frames * 2), frames))
                throw new InvalidDataException("Could not decode received recording audio.");
            int skip = Math.Min(frames, priming);
            priming -= skip;
            long audibleStart = checked(start + skip);
            // Trim a segment that overlaps already written sound or starts
            // before recording, while preserving its original sample time.
            skip += (int)Math.Min(frames - skip, Math.Max(0, EndFrame - audibleStart));
            if (skip < frames)
            {
                byte[] bytes = new byte[(frames - skip) * BytesPerFrame];
                for (int sample = 0; sample < bytes.Length / 2; sample++)
                    BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(sample * 2), stereo[skip * 2 + sample]);
                output(checked(start + skip), bytes);
                EndFrame = checked(start + frames);
                DecodedFrames += frames - skip;
            }
            start = checked(start + frames);
        }
        nextSequence = unchecked(group.Sequence + (uint)group.Packets.Length);
    }

    private void DecodePcm(byte[] packet, AudioFormat source)
    {
        int channels = source.Channels!.Value;
        if (packet.Length != 480 * channels * 2)
            throw new InvalidDataException("Invalid recording PCM packet length.");
        for (int sample = 0; sample < 480 * channels; sample++)
            decoded[sample] = BinaryPrimitives.ReadInt16LittleEndian(packet.AsSpan(sample * 2));
        if (channels == 1)
        {
            for (int frame = 0; frame < 480; frame++)
                stereo[frame * 2] = stereo[frame * 2 + 1] = decoded[frame];
        }
        else AudioPcmLayout.Convert(decoded.AsSpan(0, 480 * channels),
            new(channels, source.ChannelMask ?? 3), AudioPcmLayout.Stereo, stereo.AsSpan(0, 960));
    }

    private static long TimestampFrames(TimeSpan timestamp) =>
        checked((long)Math.Round(timestamp.TotalSeconds * SampleRate));

    internal void Reset()
    {
        decoder?.Dispose();
        decoder = null;
        format = null;
        nextSequence = null;
        priming = 0;
    }

    internal void BeginPart()
    {
        Reset();
        EndFrame = DecodedFrames = 0;
    }

    internal void SkipPastSilence(long frames) => EndFrame = Math.Max(frames, EndFrame);

    public void Dispose()
    {
        if (disposed) return;
        Reset();
        disposed = true;
    }
}
