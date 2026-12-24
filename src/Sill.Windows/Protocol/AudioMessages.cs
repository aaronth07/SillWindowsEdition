using System.Buffers.Binary;

namespace Sill.Windows.Protocol;

internal static class AudioCodec
{
    internal const string AacEld = "aac-eld";
    internal const string Pcm16 = "pcm-s16le";

    internal static string[] Offer(string preference, bool aacAvailable) => preference == Pcm16
        ? aacAvailable ? [Pcm16, AacEld] : [Pcm16]
        : aacAvailable ? [AacEld, Pcm16] : [Pcm16];

    internal static bool ValidPcm(AudioFormat format) => format is
        { Codec: Pcm16, SampleRate: 48000, Channels: 1 or 2 or 6 or 8, FramesPerPacket: 480,
            PrimingFrames: null or 0, Epoch: >= 0 and <= 65535 } && format.Cookie is null or { Length: 0 } &&
        (format.Channels == 1 ? format.ChannelMask is null or 4 : format.Channels == 2 ? format.ChannelMask is null or 3 :
            new Sill.Windows.Audio.AudioPcmLayout(format.Channels.Value, format.ChannelMask ?? 0).IsValid);

    internal static string? Choose(IEnumerable<string>? offered, params string[] supported) =>
        offered?.FirstOrDefault(codec => supported.Contains(codec, StringComparer.Ordinal));

    internal static string? Negotiate(IEnumerable<string>? offered, string preference, bool aacAvailable)
    {
        var allowed = Offer(preference, aacAvailable);
        var candidates = offered?.Where(codec => allowed.Contains(codec, StringComparer.Ordinal)).ToArray();
        if (candidates is null) return null;
        if (preference != "auto" && candidates.Contains(preference, StringComparer.Ordinal)) return preference;
        return candidates.FirstOrDefault();
    }
}

// Optional JSON fields preserve compatibility with older and newer hosts.
internal sealed record AudioFormat(string? Codec = null, int? SampleRate = null, int? Channels = null,
    int? FramesPerPacket = null, int? PrimingFrames = null, int? Bitrate = null, int? Epoch = null,
    byte[]? Cookie = null, string? Source = null, string? App = null, int? ChannelMask = null);

internal sealed record AudioPackets(ushort Epoch, uint Sequence, bool SegmentStart, byte[][] Packets);

internal sealed record AudioMessage(AudioFormat? Format = null, AudioPackets? Packets = null)
{
    internal const int MaxFormatPayload = 4096;
    internal const int MaxPacketsPayload = 16384;

    internal static AudioMessage? Parse(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty) return null;
        if (payload[0] == 1)
            return payload.Length <= MaxFormatPayload && Wire.Decode<AudioFormat>(payload[1..]) is { } format
                ? new(Format: format) : null;
        if (payload[0] != 2 || payload.Length is < 9 or > MaxPacketsPayload || payload[8] == 0)
            return null;
        var packets = new byte[payload[8]][];
        int offset = 9;
        for (int i = 0; i < packets.Length; i++)
        {
            if (payload.Length - offset < 2) return null;
            int length = BinaryPrimitives.ReadUInt16BigEndian(payload[offset..]);
            offset += 2;
            if (payload.Length - offset < length) return null;
            packets[i] = payload.Slice(offset, length).ToArray();
            offset += length;
        }
        return offset == payload.Length ? new(Packets: new(BinaryPrimitives.ReadUInt16BigEndian(payload[1..]),
            BinaryPrimitives.ReadUInt32BigEndian(payload[3..]), (payload[7] & 1) != 0, packets)) : null;
    }

    internal static byte[] SerializeFormat(AudioFormat format)
    {
        byte[] json = Wire.Encode(format);
        if (json.Length >= MaxFormatPayload) throw new ArgumentException("Audio format exceeds the protocol limit.", nameof(format));
        byte[] payload = new byte[json.Length + 1];
        payload[0] = 1;
        json.CopyTo(payload, 1);
        return payload;
    }

    internal static byte[] SerializePackets(AudioPackets packets)
    {
        if (packets.Packets.Length is < 1 or > 255 || packets.Packets.Any(packet => packet is null || packet.Length > ushort.MaxValue))
            throw new ArgumentException("Invalid audio packet count or length.", nameof(packets));
        int length = 9 + packets.Packets.Sum(packet => packet.Length + 2);
        if (length > MaxPacketsPayload) throw new ArgumentException("Audio packets exceed the protocol limit.", nameof(packets));
        byte[] payload = new byte[length];
        payload[0] = 2;
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(1), packets.Epoch);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(3), packets.Sequence);
        payload[7] = packets.SegmentStart ? (byte)1 : (byte)0;
        payload[8] = (byte)packets.Packets.Length;
        int offset = 9;
        foreach (byte[] packet in packets.Packets)
        {
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(offset), (ushort)packet.Length);
            packet.CopyTo(payload, offset + 2);
            offset += packet.Length + 2;
        }
        return payload;
    }
}
