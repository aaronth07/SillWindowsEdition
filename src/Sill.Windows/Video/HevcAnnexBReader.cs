using System.Buffers.Binary;

namespace Sill.Windows.Video;

/// <summary>Converts Annex B HEVC into Sill's four-byte length-prefixed access units.</summary>
public sealed class HevcAnnexBReader
{
    public const int MaximumAccessUnitBytes = 32 << 20;
    private readonly List<byte[]> accessUnit = [];
    private readonly Dictionary<int, byte[]> parameterSets = [];
    private readonly MemoryStream nal = new();
    private bool started;
    private bool hasVcl;
    private int pendingZeros;
    private int accessUnitBytes;

    public void Append(ReadOnlySpan<byte> bytes, Action<byte[], bool, byte[]?> emit)
    {
        while (!bytes.IsEmpty)
        {
            var value = bytes[0];
            bytes = bytes[1..];
            if (value == 0) { pendingZeros++; if (pendingZeros > MaximumAccessUnitBytes) throw new InvalidDataException("HEVC NAL exceeds the size limit."); continue; }
            if (value == 1 && pendingZeros >= 2)
            {
                if (started && nal.Length > 0) AcceptNal(nal.ToArray(), emit);
                nal.SetLength(0);
                started = true;
                pendingZeros = 0;
                continue;
            }
            if (!started) throw new InvalidDataException("HEVC stream has no Annex B start code.");
            // Only a zero can start the next delimiter. Copy compressed data in runs
            // while keeping split start codes and emulation prevention bytes intact.
            int count = bytes.IndexOf((byte)0);
            if (count < 0) count = bytes.Length;
            if (nal.Length + pendingZeros + 1 + count > MaximumAccessUnitBytes) throw new InvalidDataException("HEVC NAL exceeds the size limit.");
            while (pendingZeros > 0) { nal.WriteByte(0); pendingZeros--; }
            nal.WriteByte(value);
            nal.Write(bytes[..count]);
            bytes = bytes[count..];
        }
    }

    public void Complete(Action<byte[], bool, byte[]?> emit)
    {
        // Annex B permits trailing_zero_8bits after the last NAL.
        if (nal.Length > 0) AcceptNal(nal.ToArray(), emit);
        nal.SetLength(0);
        pendingZeros = 0;
        Flush(emit);
    }

    private void AcceptNal(byte[] bytes, Action<byte[], bool, byte[]?> emit)
    {
        if (bytes.Length < 2 || (bytes[0] & 0x80) != 0 || (bytes[1] & 7) == 0)
            throw new InvalidDataException("Invalid HEVC NAL header.");
        var type = (bytes[0] >> 1) & 63;
        if (type == 35) { Flush(emit); return; }
        if (type is >= 32 and <= 34)
        {
            if (bytes.Length > ushort.MaxValue) throw new InvalidDataException("HEVC parameter set exceeds the protocol limit.");
            if (hasVcl) Flush(emit);
            parameterSets[type] = bytes;
            return;
        }
        // The first_slice_segment_in_pic_flag also separates access units without an AUD.
        if (type <= 31 && bytes.Length >= 3 && (bytes[2] & 0x80) != 0 && hasVcl) Flush(emit);
        accessUnitBytes = checked(accessUnitBytes + 4 + bytes.Length);
        if (accessUnitBytes > MaximumAccessUnitBytes) throw new InvalidDataException("HEVC access unit exceeds the protocol limit.");
        accessUnit.Add(bytes);
        hasVcl |= type <= 31;
    }

    private void Flush(Action<byte[], bool, byte[]?> emit)
    {
        if (!hasVcl) { accessUnit.Clear(); accessUnitBytes = 0; return; }
        var keyframe = accessUnit.Any(n => ((n[0] >> 1) & 63) is >= 16 and <= 23);
        if (parameterSets.Count != 3) throw new InvalidDataException("HEVC encoder omitted VPS, SPS or PPS.");
        var payload = new byte[accessUnitBytes];
        var offset = 0;
        foreach (var bytes in accessUnit)
        {
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(offset), bytes.Length);
            bytes.CopyTo(payload, offset + 4);
            offset += 4 + bytes.Length;
        }
        byte[]? parameters = null;
        if (keyframe)
        {
            parameters = new byte[2 + parameterSets.Values.Sum(n => 2 + n.Length)];
            parameters[0] = 4;
            parameters[1] = 3;
            offset = 2;
            foreach (var type in new[] { 32, 33, 34 })
            {
                var bytes = parameterSets[type];
                BinaryPrimitives.WriteUInt16BigEndian(parameters.AsSpan(offset), (ushort)bytes.Length);
                bytes.CopyTo(parameters, offset + 2);
                offset += 2 + bytes.Length;
            }
        }
        accessUnit.Clear(); accessUnitBytes = 0; hasVcl = false;
        emit(payload, keyframe, parameters);
    }
}
