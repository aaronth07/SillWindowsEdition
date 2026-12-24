using System.Buffers.Binary;

namespace Sill.Windows.Video;

// The extension carries the IVF file header as configuration and complete IVF records as frames.
internal static class Av1Ivf
{
    internal static bool IsConfiguration(ReadOnlySpan<byte> bytes) => bytes.Length == 40 && bytes[..4].SequenceEqual("SAV1"u8) &&
        bytes[4] == 1 && bytes[5] is 8 or 10 && bytes[6] is 0 or 1 && bytes[7] == 0 && IsHeader(bytes[8..]);

    private static bool IsHeader(ReadOnlySpan<byte> bytes) => bytes.Length == 32 &&
        bytes[..4].SequenceEqual("DKIF"u8) && BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]) == 0 &&
        BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]) == 32 && bytes.Slice(8, 4).SequenceEqual("AV01"u8) &&
        BinaryPrimitives.ReadUInt16LittleEndian(bytes[12..]) is >= 64 and <= 4096 &&
        BinaryPrimitives.ReadUInt16LittleEndian(bytes[14..]) is >= 64 and <= 4096 &&
        BinaryPrimitives.ReadUInt32LittleEndian(bytes[16..]) > 0 && BinaryPrimitives.ReadUInt32LittleEndian(bytes[20..]) > 0;

    internal static bool IsFrame(ReadOnlySpan<byte> bytes) => bytes.Length > 12 && bytes.Length <= 16 << 20 &&
        BinaryPrimitives.ReadUInt32LittleEndian(bytes) == bytes.Length - 12;

    internal static async Task ReadAsync(Stream input, Func<EncodedVideoFrame, CancellationToken, ValueTask> emit,
        Func<double> timestamp, VideoProfile profile, CancellationToken ct)
    {
        byte[] header = new byte[32];
        await ReadExactlyAsync(header).ConfigureAwait(false);
        if (!IsHeader(header)) throw new InvalidDataException("The AV1 encoder produced an invalid IVF header.");
        byte[] configuration = new byte[40];
        "SAV1"u8.CopyTo(configuration); configuration[4] = 1; configuration[5] = (byte)profile.EffectiveBitDepth;
        configuration[6] = profile.Chroma444 ? (byte)1 : (byte)0; header.CopyTo(configuration, 8);
        // Every encoded record is an independently decodable keyframe. This keeps recovery and
        // codec changes compatible with the existing bounded keyframe queue.
        while (true)
        {
            byte[] recordHeader = new byte[12];
            await ReadExactlyAsync(recordHeader).ConfigureAwait(false);
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(recordHeader);
            if (length is 0 or > (16 << 20) - 12) throw new InvalidDataException("The AV1 frame exceeds the size limit.");
            byte[] frame = new byte[12 + length];
            recordHeader.CopyTo(frame, 0);
            await ReadExactlyAsync(frame.AsMemory(12)).ConfigureAwait(false);
            await emit(new(frame, true, timestamp(), configuration), ct).ConfigureAwait(false);
        }

        async Task ReadExactlyAsync(Memory<byte> bytes)
        {
            try { await input.ReadExactlyAsync(bytes, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false); }
            catch (TimeoutException error) { throw new IOException("The AV1 encoder produced no complete output for ten seconds.", error); }
        }
    }
}
