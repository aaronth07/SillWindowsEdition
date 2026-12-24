using Sill.Windows.Audio;
using Sill.Windows.Protocol;
using Sill.Windows.Viewer;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class AudioPcmLayoutTests
{
    internal static void Run()
    {
        foreach (var layout in new[] { new AudioPcmLayout(6, 0x3f), new AudioPcmLayout(6, 0x60f), new AudioPcmLayout(8, 0x63f) })
        {
            Check(AudioPcmLayout.FromWaveFormat(layout.CreateWaveFormat()) == layout,
                "Windows PCM format preserves its 5.1 or 7.1 speaker mask through native marshalling");
            var input = new short[480 * layout.Channels];
            for (int channel = 0; channel < layout.Channels; channel++) input[channel * layout.Channels + channel] = (short)(1000 + channel);
            AudioFormat? format = null;
            AudioPackets? packets = null;
            using var encoder = new PcmAudioPacketEncoder(9, layout.Channels, "test", null,
                (announced, encoded, _) => (format, packets) = (announced, encoded), layout);
            encoder.Push(input, 10);
            Check(format is not null && AudioCodec.ValidPcm(format) && format.ChannelMask == layout.Mask && packets is not null,
                "surround PCM explicitly declares a supported speaker layout");
            var roundTrip = new short[input.Length];
            Check(ViewerAudioPlayback.DecodePcm(format!, packets!.Packets[0], roundTrip) && roundTrip.SequenceEqual(input),
                "independent channel impulses retain their exact channel order without duplicated surround samples");
            Check(AudioMessage.Parse(AudioMessage.SerializeFormat(format!))?.Format?.ChannelMask == layout.Mask,
                "the optional channel mask survives protocol framing");
            Check(!ViewerAudioPlayback.DecodePcm(format! with { ChannelMask = 0 }, packets.Packets[0], roundTrip),
                "an absent or unsupported surround speaker mask is rejected");
        }
        var surround = new AudioPcmLayout(8, 0x63f);
        short[] frame = [1000, 2000, 3000, 4000, 5000, 6000, 7000, 8000];
        var six = AudioPcmLayout.Output(surround, 6);
        Check(six == new AudioPcmLayout(6, 0x60f) && AudioPcmLayout.Convert(frame, surround, six).SequenceEqual(new short[] { 1000, 2000, 3000, 4000, 6000, 7000 }),
            "7.1 to 5.1 preserves the front pair, center, and LFE while combining the corresponding rear and side channels");
        Check(AudioPcmLayout.Output(AudioPcmLayout.Stereo, 8) == AudioPcmLayout.Stereo &&
            AudioPcmLayout.Output(new(6, 0x3f), 8) == new AudioPcmLayout(6, 0x3f),
            "surround requests fall back to the real captured channel count");
        short[] maximum = Enumerable.Repeat(short.MaxValue, 8).ToArray();
        Check(AudioPcmLayout.Convert(maximum, surround, AudioPcmLayout.Stereo).All(sample => sample == short.MaxValue),
            "correlated multichannel peaks retain headroom in the stereo downmix");
        var hello = Wire.Decode<DeviceHello>(ViewerClient.EncodeHello(false, true, audioCodec: AudioCodec.Pcm16, audioChannels: 8));
        Check(hello?.AudioChannels == 8 && hello.Audio?.Contains(AudioCodec.Pcm16) == true,
            "Windows peers advertise their bounded surround PCM capability");
    }
}
