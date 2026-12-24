using Sill.Windows.Audio;
using Sill.Windows.Protocol;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class AudioPlaybackTests
{
    internal static void Run()
    {
        ViewerAudioRecoveryTests.Run();
        using var encoder = new FdkAacEncoder();
        var format = new AudioFormat(AudioCodec.AacEld, 48000, 2, encoder.FramesPerPacket,
            encoder.PrimingFrames, 128000, 1, encoder.Cookie, "test");
        Check(FdkAacDecoder.ValidFormat(format), "bundled encoder emits an ELD configuration");
        Check(!FdkAacDecoder.ValidFormat(format with { Cookie = [0x12, 0x10] }) &&
            !FdkAacDecoder.ValidFormat(format with { Channels = 8 }), "reject unsupported codec and channel count");
        using var decoder = new FdkAacDecoder(format);
        short[] input = new short[encoder.FramesPerPacket * 2], output = new short[input.Length];
        int decoded = 0;
        long energy = 0;
        for (int n = 0; n < 24; n++)
        {
            for (int i = 0; i < input.Length / 2; i++)
                input[i * 2] = input[i * 2 + 1] = (short)(5000 * Math.Sin((n * encoder.FramesPerPacket + i) * Math.PI / 48));
            if (encoder.Encode(input) is not { } packet) continue;
            Check(decoder.Decode(packet, output, encoder.FramesPerPacket), "ELD packet decodes to stereo PCM");
            decoded++;
            foreach (short sample in output) energy += Math.Abs((int)sample);
        }
        Check(decoded >= 20 && energy / (decoded * output.Length) > 1000, "generated tone survives ELD round trip");
    }
}
