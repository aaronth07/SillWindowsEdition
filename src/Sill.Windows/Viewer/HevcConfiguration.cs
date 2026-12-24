using System.Buffers.Binary;

namespace Sill.Windows.Viewer;

internal sealed record HevcConfiguration(byte[] AnnexB, int PrefixSize, HlgVideoFormat? Hlg, bool UnsupportedHdr,
    Rgb16VideoFormat? Rgb16 = null, VideoPictureInfo? Picture = null, Sdr10VideoFormat? Sdr10 = null,
    BgraVideoFormat? RawBgra = null)
{
    internal const string HlgCapability = "hevc-main10-hlg";
    internal int? BitDepth => Picture?.BitDepth;
    internal bool Chroma444 => Picture?.Chroma444 == true;

    internal static HevcConfiguration? Parse(byte[] payload)
    {
        if (payload.Length < 2 || payload.Length > 256 * 1024 || payload[0] is not (1 or 2 or 4) || payload[1] < 3)
            return null;

        using var annexB = new MemoryStream(payload.Length);
        HlgVideoFormat? hlg = null;
        Rgb16VideoFormat? rgb16 = null;
        Sdr10VideoFormat? sdr10 = null;
        VideoPictureInfo? picture = null;
        int offset = 2, required = 0, spsCount = 0;
        bool unsupportedHdr = false;
        for (int i = 0; i < payload[1]; i++)
        {
            if (payload.Length - offset < 2) return null;
            int length = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(offset));
            offset += 2;
            if (length < 2 || length > payload.Length - offset) return null;
            var nal = payload.AsSpan(offset, length);
            if (!ValidNal(nal)) return null;
            int kind = NalType(nal);
            if (kind is >= 32 and <= 34) required |= 1 << (kind - 32);
            if (kind == 33)
            {
                spsCount++;
                var format = HlgVideoFormat.TryRead(nal, out bool hdr, out bool sdr709, out var nativeSdr10);
                unsupportedHdr |= hdr && format is null;
                hlg ??= format;
                sdr10 ??= nativeSdr10;
                picture ??= HlgVideoFormat.ReadPictureInfo(nal);
                if (!hdr && sdr709 && picture is { BitDepth: 10 } info) rgb16 ??= new(info.Width, info.Height);
            }
            annexB.Write([0, 0, 0, 1]);
            annexB.Write(nal);
            offset += length;
        }
        return required == 7 && offset == payload.Length
            ? new(annexB.ToArray(), payload[0], spsCount == 1 ? hlg : null,
                unsupportedHdr || (spsCount != 1 && hlg is not null), spsCount == 1 && hlg is null ? rgb16 : null,
                spsCount == 1 ? picture : null, spsCount == 1 && hlg is null ? sdr10 : null,
                spsCount == 1 && !unsupportedHdr && hlg is null && picture is { BitDepth: 8, Width: <= 4096, Height: <= 4096 } p &&
                    (p.Width | p.Height) % 2 == 0 ? new(p.Width, p.Height, TopDown: true) : null)
            : null;
    }

    internal bool Matches(HevcConfiguration? other) =>
        other is not null && PrefixSize == other.PrefixSize && AnnexB.AsSpan().SequenceEqual(other.AnnexB);

    internal bool IsFrame(ReadOnlySpan<byte> payload, bool claimedKeyframe) => ValidateFrame(payload, claimedKeyframe, out _);

    private bool ValidateFrame(ReadOnlySpan<byte> payload, bool claimedKeyframe, out int count)
    {
        count = 0;
        int offset = 0;
        bool hasVideo = false, randomAccess = false;
        while (offset < payload.Length)
        {
            if (!TryReadNal(payload, PrefixSize, ref offset, out var nal)) return false;
            int type = NalType(nal);
            hasVideo |= type < 32;
            randomAccess |= type is >= 16 and <= 21;
            count++;
        }
        return hasVideo && (!claimedKeyframe || randomAccess);
    }

    internal bool TryReadFrame(byte[] payload, bool claimedKeyframe, out byte[] annexB)
    {
        annexB = [];
        if (!ValidateFrame(payload, claimedKeyframe, out int count)) return false;
        int offset;

        int destination = 0;
        annexB = PrefixSize == 4 ? payload : new byte[payload.Length + count * (4 - PrefixSize)];
        offset = 0;
        while (offset < payload.Length)
        {
            int prefix = offset;
            TryReadNal(payload, PrefixSize, ref offset, out var nal);
            BinaryPrimitives.WriteInt32BigEndian(annexB.AsSpan(destination), 1);
            if (PrefixSize != 4) nal.CopyTo(annexB.AsSpan(destination + 4));
            destination += 4 + offset - prefix - PrefixSize;
        }
        return true;
    }

    private static bool TryReadNal(ReadOnlySpan<byte> payload, int prefixSize, ref int offset, out ReadOnlySpan<byte> nal)
    {
        nal = default;
        if (payload.Length - offset < prefixSize) return false;
        uint length = prefixSize switch
        {
            1 => payload[offset],
            2 => BinaryPrimitives.ReadUInt16BigEndian(payload[offset..]),
            _ => BinaryPrimitives.ReadUInt32BigEndian(payload[offset..])
        };
        offset += prefixSize;
        if (length < 2 || length > payload.Length - offset) return false;
        nal = payload.Slice(offset, (int)length);
        offset += (int)length;
        return ValidNal(nal);
    }

    private static int NalType(ReadOnlySpan<byte> nal) => (nal[0] >> 1) & 63;
    private static bool ValidNal(ReadOnlySpan<byte> nal) => (nal[0] & 0x80) == 0 && (nal[1] & 7) != 0;
}

internal readonly record struct VideoPictureInfo(int Width, int Height, int BitDepth, bool Chroma444, string Codec = "HEVC");

internal readonly record struct HlgVideoFormat(int Width, int Height, int ChromaLocation)
{
    internal static VideoPictureInfo? ReadPictureInfo(ReadOnlySpan<byte> sps)
    {
        if (sps.Length < 2) return null;
        byte[] data = new byte[sps.Length - 2];
        int size = 0, zeros = 0;
        foreach (byte value in sps[2..])
        {
            if (zeros == 2 && value == 3) { zeros = 0; continue; }
            data[size++] = value;
            zeros = value == 0 ? zeros + 1 : 0;
        }
        var bits = new SpsBits(data.AsSpan(0, size));
        try
        {
            bits.Skip(4); int layers = bits.Read(3); if (layers > 6) return null;
            bits.Skip(1 + 96);
            Span<int> flags = stackalloc int[6];
            for (int i = 0; i < layers; i++) flags[i] = bits.Read(2);
            if (layers > 0) bits.Skip((8 - layers) * 2);
            for (int i = 0; i < layers; i++) { if ((flags[i] & 2) != 0) bits.Skip(88); if ((flags[i] & 1) != 0) bits.Skip(8); }
            bits.ExpGolomb(15);
            int chroma = bits.ExpGolomb(3);
            if (chroma is not (1 or 3) || chroma == 3 && bits.Flag()) return null;
            int width = bits.ExpGolomb(16384), height = bits.ExpGolomb(16384);
            if (bits.Flag())
            {
                int sub = chroma == 1 ? 2 : 1;
                width -= sub * (bits.ExpGolomb(8192) + bits.ExpGolomb(8192));
                height -= sub * (bits.ExpGolomb(8192) + bits.ExpGolomb(8192));
            }
            int luma = bits.ExpGolomb(8), chromaDepth = bits.ExpGolomb(8);
            if (width < 2 || height < 2 || luma is not (0 or 2) || luma != chromaDepth) return null;
            return new(width, height, luma + 8, chroma == 3);
        }
        catch (InvalidDataException) { return null; }
    }

    internal static HlgVideoFormat? TryRead(ReadOnlySpan<byte> sps, out bool hdr, out bool sdr709, out Sdr10VideoFormat? sdr10)
    {
        hdr = false;
        sdr709 = false;
        sdr10 = null;
        // Remove HEVC emulation-prevention bytes before reading SPS syntax elements.
        if (sps.Length < 2 || (sps[0] & 1) != 0 || (sps[1] & 0xf8) != 0) return null;
        byte[] data = new byte[sps.Length - 2];
        int size = 0, zeros = 0;
        foreach (byte value in sps[2..])
        {
            if (zeros == 2 && value == 3) { zeros = 0; continue; }
            data[size++] = value;
            zeros = value == 0 ? zeros + 1 : 0;
        }
        var bits = new SpsBits(data.AsSpan(0, size));
        try
        {
            bits.Skip(4);
            int subLayers = bits.Read(3);
            if (subLayers > 6) return null;
            bits.Skip(1);
            bits.Skip(3);
            int profile = bits.Read(5);
            hdr = profile == 2;
            uint compatibility = (uint)bits.Read(16) << 16 | (uint)bits.Read(16);
            bool main10 = profile == 2 || (compatibility & (1u << 29)) != 0;
            if (profile is not (1 or 2 or 4) && (compatibility & (3u << 29)) == 0) { hdr = true; return null; }
            bits.Skip(56);
            Span<int> subLayerFlags = stackalloc int[6];
            for (int i = 0; i < subLayers; i++) subLayerFlags[i] = bits.Read(2);
            if (subLayers > 0) bits.Skip((8 - subLayers) * 2);
            for (int i = 0; i < subLayers; i++)
            {
                if ((subLayerFlags[i] & 2) != 0) bits.Skip(88);
                if ((subLayerFlags[i] & 1) != 0) bits.Skip(8);
            }

            bits.ExpGolomb(15); // sps_seq_parameter_set_id
            int chromaFormat = bits.ExpGolomb(3);
            if (chromaFormat is not (1 or 3)) { hdr = true; return null; }
            if (chromaFormat == 3 && bits.Flag()) { hdr = true; return null; }
            int width = bits.ExpGolomb(16384), height = bits.ExpGolomb(16384);
            if (bits.Flag())
            {
                int sub = chromaFormat == 1 ? 2 : 1;
                width -= sub * (bits.ExpGolomb(8192) + bits.ExpGolomb(8192));
                height -= sub * (bits.ExpGolomb(8192) + bits.ExpGolomb(8192));
            }
            if (width < 2 || height < 2 || ((width | height) & 1) != 0) return null;
            int lumaDepth = bits.ExpGolomb(8), chromaDepth = bits.ExpGolomb(8);
            hdr = lumaDepth >= 2 || chromaDepth >= 2;
            if (lumaDepth > 2 || chromaDepth > 2) return null;
            int log2Poc = 4 + bits.ExpGolomb(12);
            for (int i = bits.Flag() ? 0 : subLayers; i <= subLayers; i++) bits.SkipExpGolomb(3);
            bits.SkipExpGolomb(6);
            if (bits.Flag() && bits.Flag()) SkipScalingLists(ref bits);
            bits.Skip(2); // AMP and sample adaptive offset flags
            if (bits.Flag())
            {
                bits.Skip(8);
                bits.SkipExpGolomb(2);
                bits.Skip(1);
            }
            SkipShortTermReferenceSets(ref bits);
            if (bits.Flag())
            {
                int count = bits.ExpGolomb(32);
                bits.Skip(count * (log2Poc + 1));
            }
            bits.Skip(2); // Temporal motion vector prediction and intra smoothing flags
            if (!bits.Flag()) return null; // VUI present
            if (bits.Flag() && bits.Read(8) == 255) bits.Skip(32);
            if (bits.Flag()) bits.Skip(1); // Overscan
            if (!bits.Flag()) return null; // Video signal type present
            bits.Skip(3);
            bool fullRange = bits.Flag();
            if (!bits.Flag()) return null; // Colour description present
            int primaries = bits.Read(8), transfer = bits.Read(8), matrix = bits.Read(8);
            sdr709 = primaries == 1 && transfer == 1 && matrix == 1;
            hdr = transfer is not (1 or 2 or 4 or 5 or 6 or 7 or 8 or 13 or 14 or 15);
            int chromaLocation = 0;
            if (bits.Flag())
            {
                chromaLocation = bits.ExpGolomb(5);
                if (bits.ExpGolomb(5) != chromaLocation) return null;
            }
            if (chromaFormat == 1 && lumaDepth == 2 && chromaDepth == 2 && !fullRange && sdr709)
                sdr10 = new(width, height, chromaLocation);
            return chromaFormat == 1 && main10 && lumaDepth == 2 && chromaDepth == 2 && !fullRange && primaries == 9 && transfer == 18 && matrix == 9
                ? new(width, height, chromaLocation) : null;
        }
        catch (InvalidDataException) { return null; }
    }

    private static void SkipScalingLists(ref SpsBits bits)
    {
        for (int size = 0; size < 4; size++)
        {
            for (int matrix = 0; matrix < 6; matrix += size == 3 ? 3 : 1)
            {
                if (bits.Flag()) bits.SkipExpGolomb(Math.Min(64, 1 << (4 + (size * 2))) + (size > 1 ? 1 : 0));
                else bits.ExpGolomb(5);
            }
        }
    }

    private static void SkipShortTermReferenceSets(ref SpsBits bits)
    {
        int setCount = bits.ExpGolomb(64);
        int previousCount = 0;
        for (int set = 0; set < setCount; set++)
        {
            if (set > 0 && bits.Flag())
            {
                bits.Skip(1);
                bits.ExpGolomb();
                int count = 0;
                for (int i = 0; i <= previousCount; i++)
                    if (bits.Flag() || bits.Flag()) count++;
                if (count > 32) throw new InvalidDataException();
                previousCount = count;
            }
            else
            {
                previousCount = bits.ExpGolomb(16) + bits.ExpGolomb(16);
                for (int i = 0; i < previousCount; i++) { bits.ExpGolomb(); bits.Skip(1); }
            }
        }
    }

    private ref struct SpsBits(ReadOnlySpan<byte> source)
    {
        private readonly ReadOnlySpan<byte> bytes = source;
        private int position;

        internal void Skip(int count)
        {
            if (count > bytes.Length * 8 - position) throw new InvalidDataException();
            position += count;
        }

        internal int Read(int count)
        {
            int start = position;
            Skip(count);
            int value = 0;
            for (int i = start; i < position; i++) value = (value << 1) | ((bytes[i / 8] >> (7 - i % 8)) & 1);
            return value;
        }

        internal bool Flag() => Read(1) != 0;

        internal int ExpGolomb(int maximum = int.MaxValue)
        {
            int zeros = 0;
            while (!Flag())
                if (++zeros > 30) throw new InvalidDataException();
            int value = (1 << zeros) - 1 + Read(zeros);
            return value <= maximum ? value : throw new InvalidDataException();
        }

        internal void SkipExpGolomb(int count)
        {
            for (int i = 0; i < count; i++) ExpGolomb();
        }
    }
}
