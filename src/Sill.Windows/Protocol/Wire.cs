using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sill.Windows.Protocol;

public enum MessageKind : byte
{
    ParameterSets = 0, Frame = 1, WindowList = 2, Thumbnail = 3, AppIcon = 4, AppList = 5,
    SelectSource = 6, LaunchApp = 7, Input = 8, Viewport = 9, Ping = 10, Pong = 11,
    ClientStats = 12, Tick = 13, CursorShape = 14, WindowCommand = 15, HostSettings = 16,
    ChangeSettings = 17, MacInfo = 18, PairRequest = 19, PairResult = 20, PairingWanted = 21,
    Goodbye = 22, Hello = 23, MacMenu = 24, PressMenuItem = 25, MacPointer = 26, FetchMenu = 27,
    Gesture = 28, Clipboard = 32, FileChunk = 34, Audio = 43, KeyframeRequest = 44, Pen = 45, NextDisplay = 47,
    FileTransfer = 49, CursorKind = 50
}

public sealed record WireMessage(MessageKind Kind, double Timestamp, bool IsKeyframe, byte[] Payload)
{
    // A queued clipboard transfer rechecks its session consent immediately before transmission.
    internal Func<bool>? CanSend { get; init; }
    // Only the viewer's explicit Send text action may copy to a host without a saved key.
    internal bool ManualClipboard { get; init; }
}

public static class Wire
{
    public const int HeaderLength = 14;
    public const int MaxClientPayload = 1 << 20;
    public const int MaxClipboardPayload = 12 << 20;
    public const int MaxPairingPayload = 4096;
    public const int MaxPenPayload = MaxClientPayload;
    public const int MaxFramePayload = 32 << 20;
    public const int MaxOtherHostPayload = 4 << 20;
    private static readonly byte[] StandardCursorHint = "{\"standard\":true}"u8.ToArray();
    private static readonly byte[] CustomCursorHint = "{\"standard\":false}"u8.ToArray();

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        AllowDuplicateProperties = false,
        MaxDepth = 24
    };

    public static async Task<WireMessage?> ReadAsync(Stream stream, int maxPayload, CancellationToken ct, int clipboardMaxPayload = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxPayload);
        var header = new byte[HeaderLength];
        if (await stream.ReadAsync(header.AsMemory(0, 1), ct).ConfigureAwait(false) == 0)
            return null;

        await stream.ReadExactlyAsync(header.AsMemory(1), ct).ConfigureAwait(false);
        var size = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(10));
        int kindCap = PayloadCap((MessageKind)header[0]);
        if (header[0] == (byte)MessageKind.Clipboard && clipboardMaxPayload > maxPayload) maxPayload = clipboardMaxPayload;
        if (size > maxPayload || size > kindCap)
            throw new InvalidDataException("Sill message exceeds the allowed size.");

        var kind = (MessageKind)header[0];
        // Drain extensions without allocating a full payload for a feature we never negotiated.
        if (size != 0 && !Enum.IsDefined(kind))
        {
            int remaining = (int)size;
            var scratch = ArrayPool<byte>.Shared.Rent(Math.Min(remaining, 16 * 1024));
            try
            {
                while (remaining > 0)
                {
                    int count = Math.Min(remaining, scratch.Length);
                    await stream.ReadExactlyAsync(scratch.AsMemory(0, count), ct).ConfigureAwait(false);
                    remaining -= count;
                }
            }
            finally { ArrayPool<byte>.Shared.Return(scratch, clearArray: true); }
            return new(kind, 0, false, []);
        }

        var payload = size == 0 ? [] : GC.AllocateUninitializedArray<byte>((int)size);
        await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        // Match StreamMessage.time before timestamps reach pacing and recording arithmetic.
        double timestamp = BinaryPrimitives.ReadDoubleBigEndian(header.AsSpan(1));
        return new(kind, Math.Abs(timestamp) < 1e11 ? timestamp : 0, header[9] == 1, payload);
    }

    public static async ValueTask WriteAsync(Stream stream, MessageKind kind, ReadOnlyMemory<byte> payload,
        CancellationToken ct, double timestamp = 0, bool keyframe = false)
    {
        var cap = PayloadCap(kind);
        if (payload.Length > cap)
            throw new InvalidDataException("Sill message exceeds the allowed size.");

        var header = new byte[HeaderLength];
        WriteHeader(header, kind, timestamp, keyframe, payload.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        if (!payload.IsEmpty)
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
    }

    internal static ValueTask WriteCursorAsync(Stream stream, byte[] shape, bool standard, CancellationToken ct, double timestamp = 0)
    {
        if (shape.Length > PayloadCap(MessageKind.CursorShape)) throw new InvalidDataException("Sill message exceeds the allowed size.");
        byte[] hint = standard ? StandardCursorHint : CustomCursorHint;
        byte[] pair = new byte[HeaderLength * 2 + hint.Length + shape.Length];
        WriteHeader(pair, MessageKind.CursorKind, timestamp, false, hint.Length);
        hint.CopyTo(pair, HeaderLength);
        int shapeOffset = HeaderLength + hint.Length;
        WriteHeader(pair.AsSpan(shapeOffset), MessageKind.CursorShape, timestamp, false, shape.Length);
        shape.CopyTo(pair, shapeOffset + HeaderLength);
        // One write keeps the hint immediately beside its PNG, including when assets are
        // evicted, frames arrive or the session's privacy state changes during transmission.
        return stream.WriteAsync(pair, ct);
    }

    private static void WriteHeader(Span<byte> header, MessageKind kind, double timestamp, bool keyframe, int length)
    {
        header[0] = (byte)kind;
        BinaryPrimitives.WriteDoubleBigEndian(header[1..], timestamp);
        header[9] = keyframe ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32BigEndian(header[10..], (uint)length);
    }

    internal static int PayloadCap(MessageKind kind) => kind switch
    {
        MessageKind.Frame => MaxFramePayload,
        MessageKind.Pen => MaxPenPayload,
        MessageKind.Clipboard => MaxClipboardPayload,
        MessageKind.FileTransfer => 512 * 1024,
        MessageKind.FileChunk => 512 * 1024 + 1024 + 22,
        _ => MaxOtherHostPayload
    };

    public static byte[] Encode<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);

    public static T? Decode<T>(ReadOnlySpan<byte> data)
    {
        try { return JsonSerializer.Deserialize<T>(data, JsonOptions); }
        catch (JsonException) { return default; }
    }

    internal static T? Decode<T>(JsonElement value)
    {
        try { return value.Deserialize<T>(JsonOptions); }
        catch (JsonException) { return default; }
    }
}
