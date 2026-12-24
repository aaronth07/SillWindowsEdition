using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Sill.Windows.Files;
using Sill.Windows.Host;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Viewer;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class FileViewerTests
{
    internal static async Task RunAsync(string? ffmpeg = null)
    {
        var root = Directory.CreateTempSubdirectory("sill-file-viewer-");
        try
        {
            await WindowsHostAsync(root.FullName, ffmpeg);
            await UpstreamFixtureAsync(root.FullName);
        }
        finally { root.Delete(true); }
        Console.WriteLine("PASS paired viewer file send and receive through Windows host and independent upstream wire fixture");
    }

    private static async Task WindowsHostAsync(string root, string? ffmpeg)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        string outgoing = Path.Combine(root, "outgoing.txt");
        await File.WriteAllTextAsync(outgoing, "generic file transfer fixture", ct);
        string hostDestination = Directory.CreateDirectory(Path.Combine(root, "host")).FullName;
        string viewerDestination = Directory.CreateDirectory(Path.Combine(root, "viewer")).FullName;
        using var hostIdentity = HostIdentity.CreateEphemeral();
        using var viewerIdentity = HostIdentity.CreateEphemeral();
        using var pairing = new PairingManager(hostIdentity, null, "File test host");
        int port = 0;
        await using var host = new StreamHost("File test host", ffmpeg ?? "unused", true,
            () => hostIdentity.CreateSignedHostInfo("File test host", port), audioCapability: false, fileDestination: hostDestination);
        host.PickFiles = _ => Task.FromResult<IReadOnlyList<string>>([outgoing]);
        host.SetShareFiles(true);
        await using var listener = new LanServer(hostIdentity, pairing, (stream, peer, token) => host.RunSessionAsync(stream, token, peer.RemoteRoute));
        await listener.StartAsync(0, ct, loopbackOnly: true);
        port = listener.Port;
        host.Start();
        var client = new ViewerClient(viewerIdentity, Path.Combine(root, "windows-pins.dpapi"), ffmpeg ?? "unused");
        await client.PairAsync("127.0.0.1", port, pairing.OpenPairingWindow(port).Code, ct);
        var commands = Channel.CreateBounded<WireMessage>(16);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int unsolicitedPrompts = 0;
        int frameCount = 0, uploadFrames = 0, uploadActive = 0, uploadDone = 0, acknowledgedChunks = 0;
        var steadyVideo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var afterUploadFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var files = new ViewerFileSession(viewerDestination, WriteFileAsync,
            (_, _) => { Interlocked.Increment(ref unsolicitedPrompts); return Task.FromResult(false); }, _ => { }, ct,
            progress: (bytes, _) => { if (bytes > 0 && Volatile.Read(ref uploadActive) == 1) Interlocked.Increment(ref acknowledgedChunks); });
        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var viewing = client.ViewAsync("127.0.0.1", port, commands.Reader,
            catalog => { if (catalog.Files == 2) ready.TrySetResult(); }, frame =>
            {
                using (frame)
                {
                    Check(frame.Bgra is { Width: 640, Height: 360 }, "coexistence fixture decodes generated video dimensions");
                    int decoded = Interlocked.Increment(ref frameCount);
                    if (Volatile.Read(ref uploadActive) == 1) Interlocked.Increment(ref uploadFrames);
                    if (Volatile.Read(ref uploadDone) == 1) afterUploadFrame.TrySetResult();
                    if (decoded >= 4) steadyVideo.TrySetResult();
                }
            }, session.Token, initialViewport: new(640, 360, 15), videoOptions: new(HardwareAcceleration: false),
            callbacks: new(Settings: settings => { if (settings.SessionPaired == true) paired.TrySetResult(); }), files: files);
        try
        {
            await ExpectedAsync(Task.WhenAll(ready.Task, paired.Task), viewing, ct);
            Check(files.Allowed(2), "paired Windows host file permissions reach actual viewer session");
            var send = files.SendFilesAsync([outgoing], new(.25, .75), null, ct);
            await ExpectedAsync(send, viewing, ct);
            Check(await File.ReadAllTextAsync(Path.Combine(hostDestination, "outgoing.txt"), ct) == "generic file transfer fixture",
                "actual viewer sends generated file through authenticated Windows host");
            var get = files.GetFilesAsync(null, ct);
            await ExpectedAsync(get, viewing, ct);
            var received = await get;
            Check(received.Count == 1 && await File.ReadAllTextAsync(received[0], ct) == "generic file transfer fixture" && unsolicitedPrompts == 0,
                "actual viewer receives its requested Windows host files without an unsolicited offer prompt");
            if (ffmpeg is not null)
            {
                await commands.Writer.WriteAsync(ViewerCommands.SelectSource(new(SourceKind.Window, 1)), ct);
                await ExpectedAsync(steadyVideo.Task, viewing, ct);
                byte[] content = Enumerable.Range(0, 2 * 1024 * 1024).Select(index => (byte)(index % 251)).ToArray();
                string uploadPath = Path.Combine(root, "coexistence.bin");
                await File.WriteAllBytesAsync(uploadPath, content, ct);
                Volatile.Write(ref uploadActive, 1);
                var uploadClock = System.Diagnostics.Stopwatch.StartNew();
                var upload = files.SendFilesAsync([uploadPath], null, null, ct);
                await ExpectedAsync(upload, viewing, ct);
                Volatile.Write(ref uploadActive, 0);
                Volatile.Write(ref uploadDone, 1);
                await ExpectedAsync(afterUploadFrame.Task, viewing, ct);
                byte[] saved = await File.ReadAllBytesAsync(Path.Combine(hostDestination, "coexistence.bin"), ct);
                Check(SHA256.HashData(saved).SequenceEqual(SHA256.HashData(content)), "video coexistence upload saves exact digest-verified content");
                Check(uploadFrames > 0 && acknowledgedChunks == 32 && frameCount > uploadFrames,
                    $"generated video continues during upload and after completion: {frameCount} frames, {uploadFrames} during upload, {acknowledgedChunks} acknowledgements");
                Console.WriteLine($"Coexistence fixture: {frameCount} decoded frames, {uploadFrames} during upload, {acknowledgedChunks} acknowledged chunks, 2 MiB digest verified in {uploadClock.Elapsed.TotalMilliseconds:F0} ms, frame after completion.");
            }
            host.SetShareFiles(false);
            // Catalog changes are delivered asynchronously; wait without touching UI or display state.
            while (files.Allowed(1))
            {
                await Task.Delay(10, ct);
                if (viewing.IsCompleted) await viewing;
            }
            try { await files.SendFilesAsync([outgoing], null, null, ct); throw new InvalidOperationException("Disabled sharing accepted another send."); }
            catch (InvalidOperationException error) when (error.Message.Contains("unavailable", StringComparison.Ordinal)) { }
        }
        finally
        {
            await session.CancelAsync();
            try { await viewing; } catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException) { }
        }

        async ValueTask WriteFileAsync(WireMessage message, CancellationToken token)
        {
            if (message.Kind == MessageKind.FileChunk && Volatile.Read(ref uploadActive) == 1)
            {
                // Pacing keeps a small loopback fixture active long enough to overlap video frames.
                await Task.Delay(8, token);
            }
            await commands.Writer.WriteAsync(message, token);
        }
    }

    // This fixture uses the pinned Swift JSON and binary layout independently of the Windows codec.
    private static async Task UpstreamFixtureAsync(string root)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        byte[] expected = Enumerable.Range(0, 70_000).Select(i => (byte)(i % 251)).ToArray();
        string outgoing = Path.Combine(root, "upstream.bin");
        await File.WriteAllBytesAsync(outgoing, expected, ct);
        using var hostIdentity = HostIdentity.CreateEphemeral();
        using var viewerIdentity = HostIdentity.CreateEphemeral();
        using var pairing = new PairingManager(hostIdentity, null, "Upstream fixture");
        var peerDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int prompts = 0;
        await using var listener = new LanServer(hostIdentity, pairing, async (stream, _, token) =>
        {
            try
            {
                var hello = await Wire.ReadAsync(stream, Wire.MaxClientPayload, token);
                Check(hello?.Kind == MessageKind.Hello, "viewer sends its upstream hello before file requests");
                using (var helloJson = JsonDocument.Parse(hello!.Payload))
                    Check(helloJson.RootElement.GetProperty("files").GetInt32() == 1,
                        "viewer advertises incoming files using pinned upstream hello field");
                await WriteJson(new { settings = new { maxFPS = 60, bitrate = 8_000_000, captureScale = 1, prioritizeSpeed = true, virtualDisplay = false }, sessionPaired = true }, MessageKind.HostSettings);
                await WriteJson(new { macName = "Upstream fixture", windows = new[] { new { id = 7U, title = "Fixture", appName = "Editor" } },
                    active = new { window = new { _0 = 7U } }, files = 2, filesDrag = 1 }, MessageKind.WindowList);
                var offer = await ReadControl("offer");
                uint transfer = offer.GetProperty("transfer").GetUInt32();
                Check(offer.GetProperty("dropWindowID").GetUInt32() == 7 && offer.GetProperty("drop").GetProperty("x").GetDouble() == .25,
                    "outgoing drag coordinates and selected source ID match upstream extension");
                var offeredFile = offer.GetProperty("files")[0];
                uint fileId = offeredFile.GetProperty("id").GetUInt32();
                Check(offeredFile.GetProperty("size").GetUInt64() == (ulong)expected.Length, "upstream offer contains exact file length");
                await WriteJson(new { op = "answer", transfer, accept = true });
                using var received = new MemoryStream();
                while (received.Length < expected.Length)
                {
                    var part = await ReadKind(MessageKind.FileChunk);
                    var body = part.Payload;
                    int nameLength = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(4));
                    Check(BinaryPrimitives.ReadUInt32BigEndian(body) == fileId && nameLength == 0 &&
                        BinaryPrimitives.ReadUInt64BigEndian(body.AsSpan(6)) == (ulong)expected.Length &&
                        BinaryPrimitives.ReadUInt64BigEndian(body.AsSpan(14)) == (ulong)received.Length,
                        "actual viewer chunks match pinned Swift empty-name and big-endian offset layout");
                    received.Write(body, 22, body.Length - 22);
                    await WriteJson(new { op = "ack", transfer, file = fileId, offset = (ulong)received.Length });
                }
                var end = await ReadControl("end");
                Check(received.ToArray().SequenceEqual(expected) && end.GetProperty("sha256").GetString() == Digest(expected),
                    "upstream fixture verifies actual viewer bytes and unpadded base64url SHA256");
                await WriteJson(new { op = "done", transfer, kept = new[] { "upstream.bin" }, place = "Fixture" });
                var pick = await ReadControl("pick");
                uint picked = pick.GetProperty("transfer").GetUInt32();
                Check(pick.GetProperty("dragFrom").GetProperty("windowID").GetUInt32() == 7 &&
                    pick.GetProperty("dragFrom").GetProperty("y").GetDouble() == .75, "pull request carries normalized source coordinates");
                await WriteJson(new { op = "offer", transfer = picked, asked = true, files = new[] { new { id = 123U, name = "returned.txt", size = 7UL } } });
                Check((await ReadControl("answer")).GetProperty("accept").GetBoolean(), "matching requested upstream offer is accepted");
                byte[] bodyOut = new byte[29];
                BinaryPrimitives.WriteUInt32BigEndian(bodyOut, 123);
                BinaryPrimitives.WriteUInt64BigEndian(bodyOut.AsSpan(6), 7);
                "fixture"u8.CopyTo(bodyOut.AsSpan(22));
                await Wire.WriteAsync(stream, MessageKind.FileChunk, bodyOut, token);
                Check((await ReadControl("ack")).GetProperty("offset").GetUInt64() == 7, "viewer acknowledges saved upstream file bytes");
                await WriteJson(new { op = "end", transfer = picked, file = 123U, sha256 = Digest("fixture"u8.ToArray()) });
                Check((await ReadControl("done")).GetProperty("kept").GetArrayLength() == 1, "viewer confirms upstream file save");
                await WriteJson(new { op = "offer", transfer = picked ^ 1U, asked = true, files = new[] { new { id = 124U, name = "unasked.txt", size = 0UL } } });
                Check(!(await ReadControl("answer")).GetProperty("accept").GetBoolean(), "unmatched asked flag requires explicit receiving consent");
                peerDone.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);

                async Task WriteJson(object value, MessageKind kind = MessageKind.FileTransfer) => await Wire.WriteAsync(stream, kind, Wire.Encode(value), token);
                async Task<WireMessage> ReadKind(MessageKind kind)
                {
                    while (await Wire.ReadAsync(stream, Wire.MaxClientPayload, token) is { } message)
                    {
                        if (message.Kind == kind) return message;
                        if (message.Kind == MessageKind.Ping) await Wire.WriteAsync(stream, MessageKind.Pong, message.Payload, token);
                    }
                    throw new EndOfStreamException();
                }
                async Task<JsonElement> ReadControl(string op)
                {
                    var message = await ReadKind(MessageKind.FileTransfer);
                    using var json = JsonDocument.Parse(message.Payload);
                    Check(json.RootElement.GetProperty("op").GetString() == op, "upstream fixture receives expected control operation");
                    return json.RootElement.Clone();
                }
            }
            catch (Exception error) { peerDone.TrySetException(error); }
        });
        await listener.StartAsync(0, ct, loopbackOnly: true);
        var client = new ViewerClient(viewerIdentity, Path.Combine(root, "upstream-pins.dpapi"), "unused");
        await client.PairAsync("127.0.0.1", listener.Port, pairing.OpenPairingWindow(listener.Port).Code, ct);
        var commands = Channel.CreateBounded<WireMessage>(16);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string destination = Directory.CreateDirectory(Path.Combine(root, "upstream-received")).FullName;
        await using var files = new ViewerFileSession(destination, commands.Writer.WriteAsync,
            (_, _) => { Interlocked.Increment(ref prompts); return Task.FromResult(false); }, _ => { }, ct);
        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var viewing = client.ViewAsync("127.0.0.1", listener.Port, commands.Reader, _ => ready.TrySetResult(), frame => frame.Dispose(), session.Token, files: files);
        try
        {
            await ExpectedAsync(ready.Task, viewing, ct);
            await ExpectedAsync(files.SendFilesAsync([outgoing], new(.25, .75), 7, ct), viewing, ct);
            var get = files.GetFilesAsync(new(7, .25, .75), ct);
            await ExpectedAsync(get, viewing, ct);
            var saved = await get;
            Check(saved.Count == 1 && await File.ReadAllTextAsync(saved[0], ct) == "fixture", "upstream requested file reaches viewer destination");
            await ExpectedAsync(peerDone.Task, viewing, ct);
            Check(prompts == 1 && !File.Exists(Path.Combine(destination, "unasked.txt")), "unrequested upstream offer cannot bypass consent with asked flag");
        }
        finally
        {
            await session.CancelAsync();
            try { await viewing; } catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException) { }
        }
    }

    private static string Digest(byte[] bytes) => Convert.ToBase64String(SHA256.HashData(bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static async Task ExpectedAsync(Task expected, Task viewing, CancellationToken ct)
    {
        if (await Task.WhenAny(expected, viewing).WaitAsync(ct) == viewing)
        {
            await viewing;
            throw new IOException("The viewer connection ended before file transfer completed.");
        }
        await expected.WaitAsync(ct);
    }
}
