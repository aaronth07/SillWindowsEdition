using System.Buffers.Binary;
using Sill.Windows.Audio;
using Sill.Windows.Protocol;
using Sill.Windows.Viewer;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class RecordingAudioTests
{
    internal static void Run()
    {
        PcmLayouts();
        Timeline();
        using (var audio = new RecordingAudio((_, _) => { }))
        {
            audio.Receive(AudioMessage.SerializeFormat(Pcm()), TimeSpan.Zero);
            var packet = Packet(200, 200);
            audio.Receive(Group(0, true, packet, packet, packet, packet), TimeSpan.FromSeconds(1.2), TimeSpan.FromSeconds(1));
            Check(audio.DecodedFrames == 1920 && audio.EndFrame == 48000, "a four-packet group ends by its receipt time when the sender clock runs ahead");
        }
        Aac();
        Console.WriteLine("PASS recording PCM layouts, AAC samples, priming, epochs, gaps and overlapping packets");
    }

    private static AudioFormat Pcm(int channels = 2, int epoch = 1) =>
        new(AudioCodec.Pcm16, 48000, channels, 480, 0, Epoch: epoch,
            ChannelMask: channels switch { 1 => 4, 2 => 3, 6 => 0x3f, _ => 0x63f });

    private static byte[] Packet(params short[] channelSamples)
    {
        byte[] result = new byte[480 * channelSamples.Length * 2];
        for (int sample = 0; sample < result.Length / 2; sample++)
            BinaryPrimitives.WriteInt16LittleEndian(result.AsSpan(sample * 2), channelSamples[sample % channelSamples.Length]);
        return result;
    }

    private static byte[] Group(uint sequence, bool start, params byte[][] packets) =>
        AudioMessage.SerializePackets(new(1, sequence, start, packets));

    private static void PcmLayouts()
    {
        foreach (int channels in new[] { 1, 2, 6, 8 })
        {
            List<(long Start, byte[] Bytes)> blocks = [];
            using var audio = new RecordingAudio((start, bytes) => blocks.Add((start, bytes.ToArray())));
            var format = Pcm(channels);
            short[] values = Enumerable.Range(0, channels).Select(channel => (short)(1000 + channel * 300)).ToArray();
            audio.Receive(AudioMessage.SerializeFormat(format), TimeSpan.Zero);
            audio.Receive(Group(0, true, Packet(values)), TimeSpan.FromMilliseconds(20));
            short[] expected = channels == 1 ? [values[0], values[0]] :
                AudioPcmLayout.Convert(values, new(channels, format.ChannelMask!.Value), AudioPcmLayout.Stereo);
            Check(blocks.Count == 1 && blocks[0].Start == 960 && blocks[0].Bytes.Length == 1920,
                "recording emits stereo 48 kHz frames for each supported PCM layout");
            for (int frame = 0; frame < 480; frame++)
            {
                Check(BinaryPrimitives.ReadInt16LittleEndian(blocks[0].Bytes.AsSpan(frame * 4)) == expected[0] &&
                    BinaryPrimitives.ReadInt16LittleEndian(blocks[0].Bytes.AsSpan(frame * 4 + 2)) == expected[1],
                    "recording preserves actual PCM samples and downmix coefficients");
            }
        }
    }

    private static void Timeline()
    {
        List<(long Start, byte[] Bytes)> blocks = [];
        using var audio = new RecordingAudio((start, bytes) => blocks.Add((start, bytes.ToArray())));
        var packet = Packet(1111, -2222);
        audio.Receive(AudioMessage.SerializeFormat(Pcm()), TimeSpan.Zero);
        audio.Receive(Group(uint.MaxValue, true, packet), TimeSpan.Zero);
        audio.Receive(Group(0, false, packet), TimeSpan.FromMilliseconds(10));
        audio.Receive(Group(0, false, packet), TimeSpan.FromMilliseconds(10));
        audio.Receive(Group(0, false, packet, packet), TimeSpan.FromMilliseconds(10));
        Check(blocks.Select(block => block.Start).SequenceEqual(new long[] { 0, 480, 960 }),
            "sequence wrap, duplicates and overlapping groups preserve samples once");
        audio.Receive(Group(4, false, packet), TimeSpan.FromMilliseconds(50));
        Check(blocks[^1].Start == 2400, "missing sequence packets remain a timed silence gap");
        audio.Receive(Group(5, false, packet), TimeSpan.FromMinutes(30));
        Check(blocks.Count == 5 && blocks[^1].Start == 30L * 60 * 48000,
            "paused audio leaves long silence gaps without allocating silence buffers");
        long end = audio.EndFrame;
        audio.Reset();
        audio.Receive(Group(6, false, packet), TimeSpan.FromMinutes(31));
        Check(audio.EndFrame == end && blocks.Count == 5, "source reset discards stale packets and keeps timeline");
        audio.Receive(AudioMessage.SerializeFormat(Pcm(epoch: 2)), TimeSpan.Zero);
        audio.Receive(Group(7, false, packet), TimeSpan.FromMinutes(31));
        Check(blocks.Count == 5, "wrong epoch cannot enter a new source recording");
        audio.Receive(AudioMessage.SerializePackets(new(2, 0, true, [packet])), TimeSpan.FromMinutes(31));
        Check(blocks.Count == 6 && blocks[^1].Start == 31L * 60 * 48000, "new source retains part time");

        using var clipped = new RecordingAudio((start, bytes) =>
            Check(start == 0 && bytes.Length == 240 * 4, "samples before recording start are trimmed"));
        clipped.Receive(AudioMessage.SerializeFormat(Pcm()), TimeSpan.Zero);
        clipped.Receive(Group(0, true, packet), TimeSpan.FromMilliseconds(-5));
        bool failed = false;
        try { clipped.Receive(Group(1, false, [1, 2]), TimeSpan.FromMilliseconds(5)); }
        catch (InvalidDataException) { failed = true; }
        Check(failed, "malformed recording audio reports a recording failure");
    }

    private static void Aac()
    {
        using var encoder = new FdkAacEncoder();
        var format = new AudioFormat(AudioCodec.AacEld, 48000, 2, encoder.FramesPerPacket,
            encoder.PrimingFrames, 128000, 1, encoder.Cookie);
        using var reference = new FdkAacDecoder(format);
        List<short> expected = [], actual = [];
        List<byte[]> packets = [];
        int priming = encoder.PrimingFrames;
        long firstStart = -1;
        using var recording = new RecordingAudio((start, bytes) =>
        {
            if (firstStart < 0) firstStart = start;
            for (int sample = 0; sample < bytes.Length / 2; sample++)
                actual.Add(BinaryPrimitives.ReadInt16LittleEndian(bytes.Span[(sample * 2)..]));
        });
        recording.Receive(AudioMessage.SerializeFormat(format), TimeSpan.Zero);
        short[] input = new short[encoder.FramesPerPacket * 2], decoded = new short[input.Length];
        uint sequence = 0;
        for (int group = 0; group < 24; group++)
        {
            for (int frame = 0; frame < encoder.FramesPerPacket; frame++)
            {
                input[frame * 2] = (short)(5000 * Math.Sin((group * encoder.FramesPerPacket + frame) * Math.PI / 48));
                input[frame * 2 + 1] = (short)-input[frame * 2];
            }
            if (encoder.Encode(input) is not { } packet) continue;
            packets.Add(packet);
            Check(reference.Decode(packet, decoded, encoder.FramesPerPacket), "generated AAC fixture decodes");
            int skip = Math.Min(priming, encoder.FramesPerPacket);
            priming -= skip;
            expected.AddRange(decoded.Skip(skip * 2));
            recording.Receive(Group(sequence, sequence == 0, packet),
                TimeSpan.FromSeconds(sequence * encoder.FramesPerPacket / 48000d));
            sequence++;
        }
        Check(actual.SequenceEqual(expected) && firstStart == encoder.PrimingFrames &&
            actual.Count > 10000 && actual.Sum(sample => Math.Abs((long)sample)) / actual.Count > 1000,
            "recorded AAC matches independent decoding sample for sample with priming removed");
        int previousSamples = actual.Count;
        for (int index = 0; index < packets.Count; index++)
            recording.Receive(Group(sequence + (uint)index, index == 0, packets[index]),
                TimeSpan.FromSeconds(1 + index * encoder.FramesPerPacket / 48000d));
        Check(actual.Skip(previousSamples).SequenceEqual(expected) &&
            recording.EndFrame == 48000 + packets.Count * encoder.FramesPerPacket,
            "AAC segment restart resets decoder and reapplies priming after paused input");
    }
}
