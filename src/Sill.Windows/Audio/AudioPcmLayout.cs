using System.Runtime.InteropServices;
using NAudio.Wave;

namespace Sill.Windows.Audio;

internal readonly record struct AudioPcmLayout(int Channels, int Mask)
{
    internal static AudioPcmLayout Mono => new(1, 4);
    internal static AudioPcmLayout Stereo => new(2, 3);
    internal bool IsValid => (Channels, Mask) is (1, 4) or (2, 3) or (6, 0x3f) or (6, 0x60f) or (8, 0x63f);
    internal static AudioPcmLayout Output(AudioPcmLayout input, int requested) => requested switch
    {
        1 => Mono,
        8 when input.Channels == 8 => input,
        6 or 8 when input.Channels == 6 => input,
        6 when input.Channels == 8 => new(6, 0x60f),
        _ => Stereo
    };

    internal static AudioPcmLayout FromWaveFormat(WaveFormat format)
    {
        if (format.Channels == 1) return Mono;
        if (format.Channels == 2) return Stereo;
        if (format is not WaveFormatExtensible) return Stereo;
        nint pointer = WaveFormat.MarshalToPtr(format);
        try
        {
            var layout = new AudioPcmLayout(format.Channels, Marshal.ReadInt32(pointer, 20));
            return layout.IsValid ? layout : Stereo;
        }
        finally { Marshal.FreeHGlobal(pointer); }
    }

    internal WaveFormat CreateWaveFormat()
    {
        if (!IsValid) throw new InvalidOperationException("Unsupported PCM channel layout.");
        if (Channels <= 2) return new WaveFormat(48000, 16, Channels);
        nint pointer = NAudio.Wave.WaveFormat.MarshalToPtr(new WaveFormatExtensible(48000, 16, Channels));
        try
        {
            // WAVEFORMATEXTENSIBLE.dwChannelMask follows the 18-byte base and
            // 2-byte valid-bit count. Speaker order follows ascending mask bits.
            Marshal.WriteInt32(pointer, 20, Mask);
            return NAudio.Wave.WaveFormat.MarshalFromPtr(pointer);
        }
        finally { Marshal.FreeHGlobal(pointer); }
    }

    internal static short[] Convert(ReadOnlySpan<short> input, AudioPcmLayout from, AudioPcmLayout to)
    {
        if (!from.IsValid || !to.IsValid || input.Length % from.Channels != 0)
            throw new ArgumentException("PCM conversion requires complete frames and a supported downmix.");
        var result = new short[input.Length / from.Channels * to.Channels];
        Convert(input, from, to, result);
        return result;
    }

    internal static void Convert(ReadOnlySpan<short> input, AudioPcmLayout from, AudioPcmLayout to, Span<short> result)
    {
        if (!from.IsValid || !to.IsValid || input.Length % from.Channels != 0 || to.Channels > from.Channels)
            throw new ArgumentException("PCM conversion requires complete frames and a supported downmix.");
        if (result.Length != input.Length / from.Channels * to.Channels)
            throw new ArgumentException("PCM conversion requires space for every output frame.");
        if (from == to) { input.CopyTo(result); return; }
        if (from.Channels == to.Channels) throw new ArgumentException("PCM channel masks must match when preserving channel count.");
        int frames = input.Length / from.Channels;
        for (int frame = 0; frame < frames; frame++)
        {
            var samples = input.Slice(frame * from.Channels, from.Channels);
            var output = result.Slice(frame * to.Channels, to.Channels);
            if (to.Channels == 6 && from.Channels == 8)
            {
                samples[..4].CopyTo(output);
                output[4] = (short)(((int)samples[4] + samples[6]) / 2);
                output[5] = (short)(((int)samples[5] + samples[7]) / 2);
                continue;
            }
            double left = samples[0], right = from.Channels == 1 ? samples[0] : samples[1];
            if (from.Channels >= 6)
            {
                // Center and surrounds use -3 dB coefficients. LFE remains in the
                // stereo downmix at -6 dB, with headroom for correlated channels.
                double gain = 1 + .70710678 * (from.Channels == 8 ? 3 : 2) + .5;
                left = (left + .70710678 * (samples[2] + samples[4] + (from.Channels == 8 ? samples[6] : 0)) + .5 * samples[3]) / gain;
                right = (right + .70710678 * (samples[2] + samples[5] + (from.Channels == 8 ? samples[7] : 0)) + .5 * samples[3]) / gain;
            }
            if (to.Channels == 1) output[0] = (short)Math.Clamp(Math.Round((left + right) / 2), short.MinValue, short.MaxValue);
            else { output[0] = (short)Math.Round(left); output[1] = (short)Math.Round(right); }
        }
    }
}
