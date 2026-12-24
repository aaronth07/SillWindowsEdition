using System.Buffers.Binary;
using Sill.Windows.Protocol;

namespace Sill.Windows.Audio;

internal sealed class PcmAudioPacketEncoder : IAudioPacketEncoder
{
    private readonly AudioFormat format;
    private readonly Action<AudioFormat, AudioPackets, double> output;
    private readonly short[] buffered;
    private readonly AudioPcmLayout inputLayout, outputLayout;
    private int filled;
    private uint sequence;
    private double? expected;
    private double segmentTimestamp;
    private long segmentFrames;

    internal PcmAudioPacketEncoder(ushort epoch, int channels, string source, string? app,
        Action<AudioFormat, AudioPackets, double> output, AudioPcmLayout? inputLayout = null)
    {
        this.inputLayout = inputLayout ?? AudioPcmLayout.Stereo;
        if (!this.inputLayout.IsValid) throw new ArgumentException("Unsupported PCM input layout.", nameof(inputLayout));
        outputLayout = AudioPcmLayout.Output(this.inputLayout, channels);
        if (channels is not (1 or 2 or 6 or 8) || outputLayout.Channels != channels) throw new ArgumentOutOfRangeException(nameof(channels));
        buffered = new short[480 * this.inputLayout.Channels];
        format = new(AudioCodec.Pcm16, 48000, channels, 480, 0, 48000 * channels * 16, epoch, Source: source, App: app,
            ChannelMask: outputLayout.Mask);
        this.output = output;
    }

    public void Push(ReadOnlySpan<short> input, double timestamp)
    {
        if (input.IsEmpty) return;
        if (input.Length % inputLayout.Channels != 0 || !double.IsFinite(timestamp)) throw new ArgumentException("Expected complete audio frames and a finite timestamp.");
        if (expected is null || Math.Abs(expected.Value - timestamp) > Math.Max(.005, input.Length / (double)inputLayout.Channels / 48000 * .25))
        {
            filled = 0; segmentFrames = 0; segmentTimestamp = timestamp;
        }
        expected = timestamp + input.Length / (double)inputLayout.Channels / 48000;
        while (!input.IsEmpty)
        {
            int count = Math.Min(buffered.Length - filled, input.Length);
            input[..count].CopyTo(buffered.AsSpan(filled));
            filled += count; input = input[count..];
            if (filled < buffered.Length) continue;
            filled = 0;
            int channels = format.Channels!.Value;
            byte[] packet = new byte[480 * channels * 2];
            short[] converted = AudioPcmLayout.Convert(buffered, inputLayout, outputLayout);
            for (int sample = 0; sample < converted.Length; sample++)
                BinaryPrimitives.WriteInt16LittleEndian(packet.AsSpan(sample * 2), converted[sample]);
            output(format, new((ushort)format.Epoch!.Value, sequence++, segmentFrames == 0, [packet]),
                segmentTimestamp + segmentFrames / 48000d);
            segmentFrames += 480;
        }
    }

    public void Dispose() { }
}
