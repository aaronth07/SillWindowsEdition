using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Sill.Windows.Files;
using Sill.Windows.Protocol;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class FileTransferSenderTests
{
    internal static async Task RunAsync()
    {
        Codec();
        var directory = Directory.CreateTempSubdirectory("sill-file-sender-");
        try
        {
            string regular = Path.Combine(directory.FullName, "sample.bin");
            string empty = Path.Combine(directory.FullName, "empty.txt");
            byte[] content = Enumerable.Range(0, 3 * FileTransferCodec.ChunkBytes + 37).Select(i => (byte)i).ToArray();
            await File.WriteAllBytesAsync(regular, content);
            await File.WriteAllBytesAsync(empty, []);
            await RoundTripAsync([regular, empty], content);
            await DeclineAsync(regular);
            await CancelAndReuseAsync(regular);
            foreach (string invalid in new[] { "beyond", "backward", "future" }) await InvalidAckAsync(regular, invalid);
            await TimeoutAsync(regular, accept: false);
            await TimeoutAsync(regular, accept: true);
            await ChangedSourceAsync(directory.FullName, false);
            await ChangedSourceAsync(directory.FullName, true);
            await PipelineAsync([regular, empty], content);
            await CancelWindowAsync(regular);
            await DelayedAckComparisonAsync(regular);
            await DuplicateStallAsync(regular);
        }
        finally { directory.Delete(true); }
        Console.WriteLine("PASS file transfer wire compatibility, acknowledged chunks, SHA256, empty files, decline, cancellation, timeouts and malformed acknowledgements");
    }

    private static void Codec()
    {
        Check((byte)MessageKind.FileChunk == 34 && (byte)MessageKind.FileTransfer == 49, "pinned upstream file message IDs");
        byte[] bytes = FileTransferCodec.Chunk(0x01020304, 9, 2, new byte[] { 5, 6 }).Payload;
        Check(bytes.Length == 24 && bytes.AsSpan(0, 6).SequenceEqual(new byte[] { 1, 2, 3, 4, 0, 0 }) &&
            BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(6)) == 9 &&
            BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(14)) == 2, "chunk header matches upstream big-endian layout");
        var chunk = FileTransferCodec.DecodeChunk(bytes);
        Check(chunk is { Id: 0x01020304, Name: "", Total: 9, Offset: 2 } && chunk.Bytes.Span.SequenceEqual(new byte[] { 5, 6 }), "chunk decodes without data loss");
        bytes[4] = 255;
        Check(FileTransferCodec.DecodeChunk(bytes) is null, "truncated name is rejected");
        Check(FileTransferCodec.DecodeChunk(new byte[22]) is null, "empty data chunk is rejected");
        var control = new FileTransferControl("pick", 7, DragFrom: new(11, .25, .75), DropWindowID: 11);
        string json = Encoding.UTF8.GetString(FileTransferCodec.Control(control).Payload);
        Check(json.Contains("\"dropWindowID\":11", StringComparison.Ordinal) && json.Contains("\"windowID\":11", StringComparison.Ordinal), "optional drag fields preserve upstream ID casing");
        Check(FileTransferCodec.DecodeControl("{\"op\":\"future\",\"transfer\":7}"u8)?.Op == "future", "unknown control operation remains available for forward compatibility");
        Check(FileTransferCodec.DecodeControl("{\"op\":3}"u8) is null && FileTransferCodec.DecodeControl(new byte[FileTransferCodec.MaxControlBytes + 1]) is null, "invalid and oversized control messages are rejected");
        Check(new TransferPoint(0, 1).IsValid && !new TransferPoint(double.NaN, 0).IsValid && !new TransferPoint(-.1, 0).IsValid, "drop coordinates require normalized finite positions");
    }

    private static async Task RoundTripAsync(string[] paths, byte[] expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var output = Channel.CreateUnbounded<WireMessage>();
        await using var sender = new FileTransferSender((message, ct) => output.Writer.WriteAsync(message, ct), windowBytes: () => FileTransferCodec.ChunkBytes);
        var operation = sender.SendAsync(paths, new(.2, .8), timeout.Token, transferId: 17, dropWindowID: 33);
        var offer = Decode(await output.Reader.ReadAsync(timeout.Token));
        Check(offer is { Op: "offer", Transfer: 17, Files.Length: 2, DropWindowID: 33 }, "sender offers selected metadata and source coordinates");
        Check(!output.Reader.TryRead(out _), "sender waits for acceptance before sending bytes");
        sender.HandleControl(new("answer", 17, Accept: true));
        using var received = new MemoryStream();
        foreach (var file in offer.Files!)
        {
            ulong offset = 0;
            while (offset < file.Size)
            {
                var wire = await output.Reader.ReadAsync(timeout.Token);
                Check(wire.Kind == MessageKind.FileChunk, "file data uses chunk message kind");
                var part = FileTransferCodec.DecodeChunk(wire.Payload)!;
                Check(part.Id == file.Id && part.Total == file.Size && part.Offset == offset && part.Bytes.Length <= FileTransferCodec.ChunkBytes,
                    "chunk ordering and byte limits match offered metadata");
                await received.WriteAsync(part.Bytes, timeout.Token);
                Check(!output.Reader.TryRead(out _), "next chunk waits for the receiver acknowledgement");
                offset += (ulong)part.Bytes.Length;
                sender.HandleControl(new("ack", 17, File: file.Id, Offset: offset));
            }
            var end = Decode(await output.Reader.ReadAsync(timeout.Token));
            byte[] digest = SHA256.HashData(file.Size == 0 ? [] : expected);
            string encoded = Convert.ToBase64String(digest).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            Check(end.Op == "end" && end.File == file.Id && end.Sha256 == encoded, "end contains unpadded base64url SHA256 of transferred content");
        }
        sender.HandleControl(new("done", 17, Kept: ["sample.bin", "empty.txt"], Place: "Downloads"));
        Check((await operation).Op == "done" && received.ToArray().SequenceEqual(expected) && !sender.IsSending, "accepted multi-file transfer completes with original bytes");
    }

    private static async Task DeclineAsync(string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        await using var sender = new FileTransferSender((message, _) =>
        {
            Check(message.Kind == MessageKind.FileTransfer, "declined transfer sends no content");
            return ValueTask.CompletedTask;
        });
        var operation = sender.SendAsync([path], null, timeout.Token, transferId: 19);
        sender.HandleControl(new("answer", 19, Accept: false, Reason: "declined"));
        try { await operation; throw new InvalidOperationException("Declined transfer unexpectedly completed."); }
        catch (IOException) { }
        Check(!sender.IsSending, "decline clears active transfer without opening locked content");
    }

    private static async Task CancelAndReuseAsync(string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var sent = new List<WireMessage>();
        await using var sender = new FileTransferSender((message, _) => { sent.Add(message); return ValueTask.CompletedTask; });
        var operation = sender.SendAsync([path], null, timeout.Token, transferId: 23);
        try { await sender.SendAsync([path], null, timeout.Token); throw new InvalidOperationException("Concurrent transfer unexpectedly started."); }
        catch (InvalidOperationException error) when (error.Message == "Another file transfer is running.") { }
        await sender.CancelAsync();
        try { await operation; throw new InvalidOperationException("Cancelled transfer unexpectedly completed."); }
        catch (OperationCanceledException) { }
        Check(sent.Count == 2 && Decode(sent[1]) is { Op: "cancel", Reason: "cancelled" }, "local cancellation tells the receiver and clears sender state");
        var next = sender.SendAsync([path], null, timeout.Token, transferId: 24);
        Check(!sender.HandleControl(new("answer", 23, Accept: true)), "late replies for a prior transfer are ignored");
        sender.HandleControl(new("answer", 24, Accept: false));
        try { await next; } catch (IOException) { }
    }

    private static async Task InvalidAckAsync(string path, string invalid)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var output = Channel.CreateUnbounded<WireMessage>();
        await using var sender = new FileTransferSender((message, ct) => output.Writer.WriteAsync(message, ct), windowBytes: () => FileTransferCodec.ChunkBytes);
        var operation = sender.SendAsync(invalid == "future" ? [path, path] : [path], null, timeout.Token, transferId: 29);
        var offer = Decode(await output.Reader.ReadAsync(timeout.Token));
        sender.HandleControl(new("answer", 29, Accept: true));
        await output.Reader.ReadAsync(timeout.Token);
        if (invalid == "backward")
        {
            sender.HandleControl(new("ack", 29, File: offer.Files![0].Id, Offset: (ulong)FileTransferCodec.ChunkBytes));
            await output.Reader.ReadAsync(timeout.Token);
        }
        sender.HandleControl(new("ack", 29, File: offer.Files![invalid == "future" ? 1 : 0].Id,
            Offset: invalid == "beyond" ? ulong.MaxValue : 0));
        try { await operation; throw new InvalidOperationException("Invalid acknowledgement unexpectedly completed."); }
        catch (InvalidDataException) { }
        Check(Decode(await output.Reader.ReadAsync(timeout.Token)) is { Op: "cancel", Reason: "damaged" }, "invalid acknowledgement cancels before more content is read");
    }

    private static async Task TimeoutAsync(string path, bool accept)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var output = Channel.CreateUnbounded<WireMessage>();
        await using var sender = new FileTransferSender((message, ct) => output.Writer.WriteAsync(message, ct), windowBytes: () => FileTransferCodec.ChunkBytes)
        {
            AnswerWait = TimeSpan.FromMilliseconds(50), StallWait = TimeSpan.FromMilliseconds(50)
        };
        var operation = sender.SendAsync([path], null, timeout.Token, transferId: 31);
        await output.Reader.ReadAsync(timeout.Token);
        if (accept)
        {
            sender.HandleControl(new("answer", 31, Accept: true));
            Check((await output.Reader.ReadAsync(timeout.Token)).Kind == MessageKind.FileChunk, "accepted timeout fixture sends its first chunk");
        }
        try { await operation; throw new InvalidOperationException("Unanswered transfer unexpectedly completed."); }
        catch (IOException error) when (error.Message.Contains("timed out", StringComparison.Ordinal)) { }
        Check(Decode(await output.Reader.ReadAsync(timeout.Token)).Reason == (accept ? "stalled" : "noAnswer") && !sender.IsSending,
            "answer and stalled-progress deadlines cancel with the upstream reason");
    }

    private static async Task ChangedSourceAsync(string directory, bool replace)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        string path = Path.Combine(directory, "changed.bin");
        await File.WriteAllBytesAsync(path, new byte[] { 1 });
        var output = Channel.CreateUnbounded<WireMessage>();
        await using var sender = new FileTransferSender((message, ct) => output.Writer.WriteAsync(message, ct));
        var operation = sender.SendAsync([path], null, timeout.Token, transferId: 37);
        await output.Reader.ReadAsync(timeout.Token);
        if (replace)
        {
            string replacement = Path.Combine(directory, "replacement.bin");
            await File.WriteAllBytesAsync(replacement, new byte[] { 2 });
            File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(path));
            File.Move(replacement, path, overwrite: true);
        }
        else await File.WriteAllBytesAsync(path, new byte[] { 1, 2 });
        sender.HandleControl(new("answer", 37, Accept: true));
        try { await operation; throw new InvalidOperationException("Changed source unexpectedly transferred."); }
        catch (IOException error) when (error.Message.Contains("changed", StringComparison.Ordinal)) { }
        var cancel = await output.Reader.ReadAsync(timeout.Token);
        Check(cancel.Kind == MessageKind.FileTransfer && Decode(cancel) is { Op: "cancel", Reason: "cantRead" },
            "resized or replaced files cancel before content is sent");
    }

    private static async Task PipelineAsync(string[] paths, byte[] content)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var output = Channel.CreateUnbounded<WireMessage>();
        await using var sender = new FileTransferSender((message, ct) => output.Writer.WriteAsync(message, ct));
        var operation = sender.SendAsync(paths, null, timeout.Token, transferId: 41);
        var offer = Decode(await output.Reader.ReadAsync(timeout.Token));
        sender.HandleControl(new("answer", 41, Accept: true));
        ulong offset = 0;
        ulong previousAck = 0;
        using var received = new MemoryStream();
        while (offset < (ulong)content.Length)
        {
            ulong windowEnd = Math.Min(offset + 128 * 1024UL, (ulong)content.Length);
            while (offset < windowEnd)
            {
                var part = FileTransferCodec.DecodeChunk((await output.Reader.ReadAsync(timeout.Token)).Payload)!;
                Check(part.Offset == offset, "pipelined chunks keep ascending offsets");
                received.Write(part.Bytes.Span);
                offset += (ulong)part.Bytes.Length;
            }
            Check(!output.Reader.TryRead(out _), "pipelining stays within the shared 128 KiB window");
            sender.HandleControl(new("ack", 41, File: offer.Files![0].Id, Offset: previousAck));
            sender.HandleControl(new("ack", 41, File: offer.Files![0].Id, Offset: offset));
            previousAck = offset;
        }
        Check(Decode(await output.Reader.ReadAsync(timeout.Token)).Op == "end", "pipelined file end follows complete acknowledgement");
        sender.HandleControl(new("ack", 41, File: offer.Files![0].Id, Offset: offset));
        var emptyEnd = Decode(await output.Reader.ReadAsync(timeout.Token));
        Check(emptyEnd.Op == "end" && emptyEnd.File == offer.Files![1].Id, "next empty file follows the previous file end");
        sender.HandleControl(new("done", 41, Kept: ["sample.bin", "empty.txt"]));
        await operation;
        Check(received.ToArray().SequenceEqual(content), "cumulative and duplicate acknowledgements preserve complete file bytes");
    }

    private static async Task CancelWindowAsync(string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var output = Channel.CreateUnbounded<WireMessage>();
        await using var sender = new FileTransferSender((message, ct) => output.Writer.WriteAsync(message, ct));
        var operation = sender.SendAsync([path], null, timeout.Token, transferId: 43);
        await output.Reader.ReadAsync(timeout.Token);
        sender.HandleControl(new("answer", 43, Accept: true));
        for (int i = 0; i < 2; i++) Check((await output.Reader.ReadAsync(timeout.Token)).Kind == MessageKind.FileChunk, "full window is sent before acknowledgement");
        await sender.CancelAsync();
        try { await operation; throw new InvalidOperationException("Cancelled pipeline unexpectedly completed."); }
        catch (OperationCanceledException) { }
        Check(Decode(await output.Reader.ReadAsync(timeout.Token)) is { Op: "cancel", Reason: "cancelled" } && !output.Reader.TryRead(out _),
            "cancelling a full window stops further reads and sends cancellation");
    }

    private static async Task DelayedAckComparisonAsync(string path)
    {
        var single = await MeasureAsync(FileTransferCodec.ChunkBytes);
        var shared = await MeasureAsync(128 * 1024);
        Check(single.Rounds == 4 && shared.Rounds == 2, "shared window halves delayed-ACK round trips for four chunks");
        Console.WriteLine($"Delayed ACK fixture: one chunk {single.Rounds} rounds ({single.Elapsed:F1} ms); shared window {shared.Rounds} rounds ({shared.Elapsed:F1} ms).");

        async Task<(int Rounds, double Elapsed)> MeasureAsync(int window)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var output = Channel.CreateUnbounded<WireMessage>();
            await using var sender = new FileTransferSender((message, ct) => output.Writer.WriteAsync(message, ct), windowBytes: () => window);
            var operation = sender.SendAsync([path], null, timeout.Token, transferId: 47);
            var offer = Decode(await output.Reader.ReadAsync(timeout.Token));
            sender.HandleControl(new("answer", 47, Accept: true));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            ulong offset = 0;
            int rounds = 0;
            while (offset < offer.Files![0].Size)
            {
                ulong end = Math.Min(offset + (ulong)window, offer.Files[0].Size);
                while (offset < end)
                    offset += (ulong)FileTransferCodec.DecodeChunk((await output.Reader.ReadAsync(timeout.Token)).Payload)!.Bytes.Length;
                await Task.Delay(10, timeout.Token);
                rounds++;
                sender.HandleControl(new("ack", 47, File: offer.Files[0].Id, Offset: offset));
            }
            Check(Decode(await output.Reader.ReadAsync(timeout.Token)).Op == "end", "delayed peer receives file end");
            sender.HandleControl(new("done", 47, Kept: ["sample.bin"]));
            await operation;
            return (rounds, clock.Elapsed.TotalMilliseconds);
        }
    }

    private static async Task DuplicateStallAsync(string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var output = Channel.CreateUnbounded<WireMessage>();
        await using var sender = new FileTransferSender((message, ct) => output.Writer.WriteAsync(message, ct))
            { StallWait = TimeSpan.FromMilliseconds(50) };
        var operation = sender.SendAsync([path], null, timeout.Token, transferId: 53);
        var offer = Decode(await output.Reader.ReadAsync(timeout.Token));
        sender.HandleControl(new("answer", 53, Accept: true));
        for (int i = 0; i < 2; i++) await output.Reader.ReadAsync(timeout.Token);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!operation.IsCompleted && clock.Elapsed < TimeSpan.FromMilliseconds(250))
        {
            sender.HandleControl(new("ack", 53, File: offer.Files![0].Id, Offset: 0));
            await Task.Delay(5, timeout.Token);
        }
        Check(operation.IsCompleted, "duplicate acknowledgements cannot extend the stalled-progress deadline");
        try { await operation; throw new InvalidOperationException("Duplicate-only acknowledgements unexpectedly completed."); }
        catch (IOException error) when (error.Message.Contains("timed out", StringComparison.Ordinal)) { }
        Check(Decode(await output.Reader.ReadAsync(timeout.Token)) is { Op: "cancel", Reason: "stalled" }, "duplicate-only replies cancel with stalled reason");
    }

    private static FileTransferControl Decode(WireMessage message) => FileTransferCodec.DecodeControl(message.Payload)
        ?? throw new InvalidDataException("Expected file transfer control.");
}
