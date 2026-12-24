using Sill.Windows.Protocol;

namespace Sill.Windows.Audio;

internal interface IAudioPacketEncoder : IDisposable
{
    void Push(ReadOnlySpan<short> input, double timestamp);
}

internal sealed class AudioPacketEncoder(ushort epoch, string source, string? app,
    Action<AudioFormat, AudioPackets, double> output, AudioPcmLayout? inputLayout = null) : IAudioPacketEncoder
{
    private FdkAacEncoder encoder = new();
    private readonly short[] buffered = new short[1024];
    private int filled;
    private long segmentFrames;
    private uint sequence;
    private double? expected;
    private double segmentTimestamp;

    public void Push(ReadOnlySpan<short> input, double timestamp)
    {
        short[]? mixed = null;
        if (inputLayout is { Channels: > 2 } layout)
        {
            mixed = AudioPcmLayout.Convert(input, layout, AudioPcmLayout.Stereo);
            input = mixed;
        }
        if (input.IsEmpty) return;
        if (input.Length % 2 != 0 || !double.IsFinite(timestamp))
            throw new ArgumentException("Audio requires complete stereo frames and a finite timestamp.");
        double duration = input.Length / 2d / 48000;
        bool discontinuity = expected is { } next && Math.Abs(next - timestamp) > Math.Max(0.005, duration * 0.25);
        if (expected is null || discontinuity)
        {
            if (discontinuity)
            {
                encoder.Dispose();
                encoder = new();
            }
            filled = 0;
            segmentFrames = 0;
            segmentTimestamp = timestamp - encoder.PrimingFrames / 48000d;
        }
        expected = timestamp + duration;
        while (!input.IsEmpty)
        {
            int count = Math.Min(buffered.Length - filled, input.Length);
            input[..count].CopyTo(buffered.AsSpan(filled));
            filled += count;
            input = input[count..];
            if (filled < buffered.Length) continue;
            filled = 0;
            if (encoder.Encode(buffered) is { } packet)
            {
                var format = new AudioFormat(AudioCodec.AacEld, 48000, 2, encoder.FramesPerPacket,
                    encoder.PrimingFrames, 128000, epoch, encoder.Cookie, source, app);
                output(format, new(epoch, sequence++, segmentFrames == 0, [packet]),
                    segmentTimestamp + segmentFrames / 48000d);
                segmentFrames += encoder.FramesPerPacket;
            }
        }
    }

    public void Dispose() => encoder.Dispose();
}
