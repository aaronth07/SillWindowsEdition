using System.Buffers.Binary;
using System.Text;
using Sill.Windows.Protocol;

namespace Sill.Windows.Files;

internal sealed record TransferFile(uint Id, string Name, ulong Size, string? Type = null);
internal sealed record TransferPoint(double X, double Y)
{
    internal bool IsValid => double.IsFinite(X) && double.IsFinite(Y) && X is >= 0 and <= 1 && Y is >= 0 and <= 1;
}
internal sealed record TransferDragPoint(uint WindowID, double X, double Y);

internal sealed record FileTransferControl(string Op, uint? Transfer = null, TransferFile[]? Files = null,
    TransferPoint? Drop = null, bool? Asked = null, bool? Accept = null, uint? File = null, ulong? Offset = null,
    string? Sha256 = null, string[]? Kept = null, string? Place = null, string? DroppedInto = null,
    string? DropRefused = null, string? Reason = null, string? Message = null,
    uint? DropWindowID = null, TransferDragPoint? DragFrom = null, bool? Sync = null);

internal sealed record TransferChunk(uint Id, string Name, ulong Total, ulong Offset, ReadOnlyMemory<byte> Bytes);

internal static class FileTransferCodec
{
    internal const int MaxControlBytes = 512 * 1024;
    internal const int MaxChunkBytes = 512 * 1024;
    internal const int ChunkBytes = 64 * 1024;
    internal const int MaxFiles = 500;
    internal const ulong MaxTransferBytes = 100_000_000_000;
    internal const int MaxChunkPayload = MaxChunkBytes + 1024 + 22;
    private static readonly UTF8Encoding strictUtf8 = new(false, true);

    internal static WireMessage Control(FileTransferControl control)
    {
        byte[] payload = Wire.Encode(control);
        if (payload.Length > MaxControlBytes) throw new InvalidDataException("The file transfer control message is too large.");
        return new(MessageKind.FileTransfer, 0, false, payload);
    }

    internal static FileTransferControl? DecodeControl(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is 0 or > MaxControlBytes) return null;
        var control = Wire.Decode<FileTransferControl>(bytes);
        // Sill Folder offers use the ordinary offer op with different consent and storage rules.
        // Neither endpoint negotiates sync. Never turn one into an ordinary transfer.
        return string.IsNullOrEmpty(control?.Op) || control.Sync == true ? null : control;
    }

    internal static WireMessage Chunk(uint id, ulong total, ulong offset, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is 0 or > MaxChunkBytes || offset > total || (ulong)bytes.Length > total - offset)
            throw new InvalidDataException("The file transfer chunk is outside the offered file.");
        byte[] payload = new byte[22 + bytes.Length];
        BinaryPrimitives.WriteUInt32BigEndian(payload, id);
        BinaryPrimitives.WriteUInt64BigEndian(payload.AsSpan(6), total);
        BinaryPrimitives.WriteUInt64BigEndian(payload.AsSpan(14), offset);
        bytes.CopyTo(payload.AsSpan(22));
        return new(MessageKind.FileChunk, 0, false, payload);
    }

    internal static TransferChunk? DecodeChunk(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is < 22 or > MaxChunkPayload) return null;
        var data = bytes.Span;
        int nameLength = BinaryPrimitives.ReadUInt16BigEndian(data[4..]);
        if (nameLength > 1024 || bytes.Length <= 22 + nameLength || bytes.Length - 22 - nameLength > MaxChunkBytes) return null;
        try
        {
            string name = strictUtf8.GetString(data.Slice(6, nameLength));
            ulong total = BinaryPrimitives.ReadUInt64BigEndian(data[(6 + nameLength)..]);
            ulong offset = BinaryPrimitives.ReadUInt64BigEndian(data[(14 + nameLength)..]);
            var content = bytes[(22 + nameLength)..];
            if (offset > total || (ulong)content.Length > total - offset) return null;
            return new(BinaryPrimitives.ReadUInt32BigEndian(data), name, total, offset, content);
        }
        catch (DecoderFallbackException) { return null; }
    }
}
