using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Sill.Windows.Files;
using Sill.Windows.Protocol;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class FileReceiverTests
{
    internal static async Task RunAsync()
    {
        Check(FileTransferCodec.DecodeControl("""{"op":"offer","transfer":1,"sync":true,"files":[{"id":1,"name":"file","size":0}]}"""u8) is null,
            "a folder sync offer cannot enter ordinary file transfer");
        Check(FileTransferCodec.DecodeControl("""{"op":"offer","sync":true,"sync":false}"""u8) is null,
            "conflicting folder sync flags are rejected");
        Check(FileTransferCodec.DecodeControl("""{"op":"offer","sync":false,"transfer":1}"""u8) is { Op: "offer", Transfer: 1 },
            "explicitly ordinary file offers remain readable");
        var directory = Directory.CreateTempSubdirectory("sill-files-test-");
        try
        {
            var sent = new ConcurrentQueue<FileTransferControl>();
            var saved = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool allowed = true;
            await using var receiver = new FileTransferReceiver(directory.FullName,
                (message, _) => { sent.Enqueue(FileTransferCodec.DecodeControl(message.Payload)!); return ValueTask.CompletedTask; },
                (_, _) => Task.FromResult(true), (_, paths) => saved.TrySetResult(paths), () => allowed);
            byte[] content = "example file"u8.ToArray();
            File.WriteAllText(Path.Combine(directory.FullName, "existing.txt"), "existing");
            await receiver.HandleControlAsync(new("offer", Transfer: 10,
                Files: [new(1, "existing.txt", (ulong)content.Length), new(2, "../empty.txt", 0)]));
            await Until(() => sent.Any(x => x.Op == "answer" && x.Accept == true));
            await receiver.HandleChunkAsync(new(1, "", (ulong)content.Length, 0, content));
            Check(sent.Any(x => x.Op == "ack" && x.Offset == (ulong)content.Length), "receiver acknowledges written bytes");
            await receiver.HandleControlAsync(new("end", Transfer: 10, File: 1, Sha256: Digest(content)));
            await receiver.HandleControlAsync(new("end", Transfer: 10, File: 2, Sha256: Digest([])));
            var result = await saved.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(result.Count == 2 && File.ReadAllBytes(result[0]).SequenceEqual(content) && new FileInfo(result[1]).Length == 0,
                "verified files including an empty file are saved");
            Check(File.ReadAllText(Path.Combine(directory.FullName, "existing.txt")) == "existing" && Path.GetFileName(result[0]) != "existing.txt", "existing file remains unchanged");
            Check(result.All(path => Path.GetDirectoryName(path) == directory.FullName), "remote names cannot escape destination");
            Check(File.ReadAllText(result[0] + ":Zone.Identifier").Contains("ZoneId=3"), "received file has Windows security zone metadata");
            Check(sent.Any(x => x.Op == "done" && x.Kept?.Length == 2 && x.Place == "Sill"), "done reports names without a local path");
            await receiver.HandleControlAsync(new("offer", Transfer: 11, Files: [new(3, "bad.txt", 1)]));
            await Until(() => sent.Any(x => x.Transfer == 11 && x.Accept == true));
            await receiver.HandleChunkAsync(new(3, "", 1, 1, new byte[] { 1 }));
            Check(sent.Any(x => x.Transfer == 11 && x.Op == "cancel" && x.Reason == "damaged"), "out of order bytes cancel transfer");
            Check(!Directory.EnumerateFiles(directory.FullName, ".sill-*.part").Any(), "damaged partial is deleted");
            allowed = false;
            await receiver.HandleControlAsync(new("offer", Transfer: 12, Files: [new(4, "blocked", 0)]));
            Check(sent.Any(x => x.Transfer == 12 && x.Accept == false), "disabled sharing refuses offer");
            Check(FileTransferReceiver.SafeName("CON.txt") == "File CON.txt" && !FileTransferReceiver.SafeName("a\\b\u202e.txt").Contains('\\'),
                "Windows reserved names, separators and formatting characters are cleaned");
            var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pendingSent = new ConcurrentQueue<FileTransferControl>();
            await using var pending = new FileTransferReceiver(directory.FullName,
                (message, _) => { pendingSent.Enqueue(FileTransferCodec.DecodeControl(message.Payload)!); return ValueTask.CompletedTask; },
                (_, _) => decision.Task, (_, _) => { }, () => true);
            await pending.HandleControlAsync(new("offer", Transfer: 20, Asked: true, Files: [new(5, "pending.txt", 1)]));
            await pending.HandleChunkAsync(new(5, "", 1, 0, new byte[] { 1 }));
            Check(!Directory.EnumerateFiles(directory.FullName, ".sill-*.part").Any(), "unconfirmed offer writes nothing even when asked is set");
            await pending.HandleControlAsync(new("cancel", Transfer: 20));
            decision.TrySetResult(true);
            await Task.Delay(30);
            Check(!pendingSent.Any(x => x.Transfer == 20 && x.Accept == true), "cancelled consent cannot later accept");
            await pending.HandleControlAsync(new("offer", Transfer: 21, Files: [new(6, "hash.txt", 1)]));
            await Until(() => pendingSent.Any(x => x.Transfer == 21 && x.Accept == true));
            await pending.HandleChunkAsync(new(6, "", 1, 0, new byte[] { 1 }));
            await pending.HandleControlAsync(new("end", Transfer: 21, File: 6, Sha256: Digest(new byte[] { 2 })));
            Check(pendingSent.Any(x => x.Transfer == 21 && x.Reason == "damaged") && !File.Exists(Path.Combine(directory.FullName, "hash.txt")),
                "hash mismatch removes the partial without publishing it");
            var partialMessages = new ConcurrentQueue<FileTransferControl>();
            IReadOnlyList<string>? partial = null;
            bool completed = false;
            await using var partialReceiver = new FileTransferReceiver(directory.FullName,
                (message, _) => { partialMessages.Enqueue(FileTransferCodec.DecodeControl(message.Payload)!); return ValueTask.CompletedTask; },
                (_, _) => Task.FromResult(true), (_, _) => completed = true, () => true, partialCompleted: paths => partial = paths);
            await partialReceiver.HandleControlAsync(new("offer", Transfer: 30,
                Files: [new(10, "verified.txt", 1), new(11, "unfinished.txt", 1)]));
            await Until(() => partialMessages.Any(x => x.Transfer == 30 && x.Accept == true));
            await partialReceiver.HandleChunkAsync(new(10, "", 1, 0, new byte[] { 3 }));
            await partialReceiver.HandleControlAsync(new("end", Transfer: 30, File: 10, Sha256: Digest(new byte[] { 3 })));
            await partialReceiver.HandleControlAsync(new("cancel", Transfer: 30));
            Check(!completed && partial is { Count: 1 } && File.ReadAllBytes(partial[0]).SequenceEqual(new byte[] { 3 }) &&
                !File.Exists(Path.Combine(directory.FullName, "unfinished.txt")),
                "canceled multi-file transfer exposes only completed verified files without signaling success");
            await using var failing = new FileTransferReceiver(directory.FullName,
                (message, _) => { partialMessages.Enqueue(FileTransferCodec.DecodeControl(message.Payload)!); return ValueTask.CompletedTask; },
                (_, _) => Task.FromResult(true), (_, _) => { }, () => true);
            await failing.HandleControlAsync(new("offer", Transfer: 31, Files: [new(12, "interrupted.txt", 1)]));
            await Until(() => partialMessages.Any(x => x.Transfer == 31 && x.Accept == true));
            var field = typeof(FileTransferReceiver).GetField("stream", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var current = (FileStream)field.GetValue(failing)!;
            string temporary = current.Name;
            current.Dispose();
            field.SetValue(failing, new CloseFailure(temporary));
            await failing.StopAsync("cantSave", tellPeer: false);
            Check(!File.Exists(temporary) && field.GetValue(failing) == null, "close failure still discards the partial file");
            await failing.HandleControlAsync(new("offer", Transfer: 32, Files: [new(13, "next.txt", 1)]));
            await Until(() => partialMessages.Any(x => x.Transfer == 32 && x.Accept == true));
        }
        finally { directory.Delete(true); }
    }

    private sealed class CloseFailure(string path) : FileStream(path, FileMode.Open, FileAccess.Write)
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) throw new IOException("Simulated close failure.");
        }
    }

    private static string Digest(byte[] data) => Convert.ToBase64String(SHA256.HashData(data)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static async Task Until(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(10, deadline.Token);
    }
}
