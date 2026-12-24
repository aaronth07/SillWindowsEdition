using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Video;
using Sill.Windows.Viewer;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

// Measure arrival at the viewer's control callback, independently of presentation and scanout.
internal static class ViewerLatencyTests
{
    internal static async Task RunAsync(string ffmpeg)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await CheckQueueAsync(timeout.Token);
        foreach (int width in new[] { 1920, 3840 })
        {
            int height = width * 9 / 16;
            var sample = await ViewerDecoderPerformanceTests.EncodeAsync(ffmpeg, width, height, 60, false, timeout.Token);
            var frames = new List<EncodedVideoFrame>();
            var parser = new HevcAnnexBReader();
            void Add(byte[] data, bool key, byte[]? sets) => frames.Add(new(data, key, 0, sets));
            parser.Append(sample, Add);
            parser.Complete(Add);
            Check(frames.Count == 60 && frames[0].IsKeyframe && frames[0].ParameterSets != null, "one second of motion");
            await MeasureAsync(ffmpeg, width, height, frames, timeout.Token);
        }
    }

    internal static async Task CheckQueueAsync(CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(TimeSpan.FromSeconds(5));
        var recovery = new ViewerKeyframeRecovery();
        var queue = new ViewerFrameQueue(recovery);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new List<byte>();
        var consumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async ValueTask<bool?> Write(byte[] data, bool key, CancellationToken token)
        {
            seen.Add(data[0]);
            if (data[0] == 1)
            {
                started.TrySetResult();
                await unblock.Task.WaitAsync(token);
            }
            if (data[0] == 3) consumed.TrySetResult();
            return true;
        }
        var pump = queue.RunAsync(Write, lifetime.Token);
        try
        {
            queue.Submit(new(MessageKind.Frame, 0, true, [1]));
            await started.Task.WaitAsync(lifetime.Token);
            using var wakeup = new CancellationTokenSource();
            recovery.ArmSender(wakeup, Environment.TickCount64 + 30_000);
            for (int i = 0; i < 80; i++) queue.Submit(new(MessageKind.Frame, 0, false, [2]));
            try { await Task.Delay(Timeout.Infinite, wakeup.Token).WaitAsync(TimeSpan.FromSeconds(2), ct); }
            catch (OperationCanceledException) when (wakeup.IsCancellationRequested) { }
            recovery.DisarmSender();
            Check(recovery.NextRequest != long.MaxValue, "overload requests a fresh keyframe");
            queue.Submit(new(MessageKind.Frame, 0, true, [3]));
            unblock.TrySetResult();
            await consumed.Task.WaitAsync(lifetime.Token);
            await queue.ResetAsync();
            Check(seen.SequenceEqual(new byte[] { 1, 3 }) && recovery.NextRequest == long.MaxValue,
                "an incomplete group of pictures is discarded before the next keyframe");
        }
        finally
        {
            await lifetime.CancelAsync();
            try { await pump; } catch (OperationCanceledException) { }
        }
    }

    private static async Task MeasureAsync(string ffmpeg, int width, int height, List<EncodedVideoFrame> frames, CancellationToken ct)
    {
        using var host = HostIdentity.CreateEphemeral();
        using var device = HostIdentity.CreateEphemeral();
        using var pairing = new PairingManager(host, null, "Sample host");
        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var commands = Channel.CreateUnbounded<WireMessage>();
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delays = new List<double>();
        int decoded = 0, stalls = 0, keys = 0, switches = 0;
        long lastSwitch = 0;
        var startup = new List<double>();
        string mode = "";
        const int count = 720;
        await using var server = new LanServer(host, pairing, async (stream, _, token) =>
        {
            try
            {
                Check((await Wire.ReadAsync(stream, Wire.MaxClientPayload, token))?.Kind == MessageKind.Hello, "viewer Hello");
                async Task ReadAsync()
                {
                    while (await Wire.ReadAsync(stream, Wire.MaxClientPayload, token) is { } command)
                        if (command.Kind == MessageKind.KeyframeRequest) Interlocked.Increment(ref keys);
                }
                var read = ReadAsync();
                long started = Stopwatch.GetTimestamp();
                for (int i = 0; i < count; i++)
                {
                    double wait = i / 60d - Stopwatch.GetElapsedTime(started).TotalSeconds;
                    if (wait > 0) await Task.Delay(TimeSpan.FromSeconds(wait), token);
                    if (i % 240 == 0)
                    {
                        uint id = (uint)(1 + i / 240);
                        var catalog = new RemoteCatalog("Test host", [new(id, "Document", "Editor", Width: width, Height: height)],
                            false, 1, Wire.Decode<JsonElement>(ViewerCommands.SelectSource(new(SourceKind.Window, id)).Payload));
                        Interlocked.Exchange(ref lastSwitch, Stopwatch.GetTimestamp());
                        await Wire.WriteAsync(stream, MessageKind.WindowList, Wire.Encode(catalog), token);
                    }
                    var frame = frames[i % frames.Count];
                    if (frame.ParameterSets is { } sets) await Wire.WriteAsync(stream, MessageKind.ParameterSets, sets, token);
                    await Wire.WriteAsync(stream, MessageKind.Frame, frame.Payload, token, keyframe: frame.IsKeyframe);
                    await Wire.WriteAsync(stream, MessageKind.MacPointer,
                        Wire.Encode(new RemotePointer(.5, .5, true, Stopwatch.GetTimestamp())), token);
                }
                sent.TrySetResult();
                await read;
            }
            catch (Exception error) { sent.TrySetException(error); }
        });
        server.SetRequirePairing(false);
        await server.StartAsync(0, ct, loopbackOnly: true);
        var viewer = new ViewerClient(device, Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), ffmpeg);
        var viewing = viewer.ViewAsync("127.0.0.1", server.Port, commands.Reader, _ => Interlocked.Increment(ref switches), frame =>
        {
            using (frame)
            {
                mode = frame.DecodeMode;
                long start = Interlocked.Exchange(ref lastSwitch, 0);
                if (start != 0) lock (startup) startup.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                // One brief decoder output stall models a busy renderer during the second app.
                if (Volatile.Read(ref switches) == 2 && Volatile.Read(ref decoded) >= 340 && Interlocked.Exchange(ref stalls, 1) == 0)
                    Thread.Sleep(350);
                Interlocked.Increment(ref decoded);
            }
        }, session.Token, new(Pointer: pointer =>
        {
            delays.Add(Stopwatch.GetElapsedTime(pointer.Seen!.Value).TotalMilliseconds);
            if (delays.Count == count) complete.TrySetResult();
        }));
        try
        {
            await await Task.WhenAny(Task.WhenAll(sent.Task, complete.Task), viewing).WaitAsync(ct);
            Check(complete.Task.IsCompletedSuccessfully && sent.Task.IsCompletedSuccessfully, "all pointer updates arrived");
            var until = Stopwatch.StartNew();
            while (Volatile.Read(ref decoded) < count && until.Elapsed.TotalMilliseconds < 450) await Task.Delay(10, ct);
            Check(switches == 3 && stalls == 1 && startup.Count == 3 && decoded > count / 2, "active source changes and decoder stall");
            double[] sorted = delays.Order().ToArray();
            double[] steady = delays.Skip(60).Take(180).Order().ToArray();
            Console.WriteLine($"CONTROL {width}x{height} {mode}: {count} TLS updates, {decoded} decoded, {keys} keyframe requests. " +
                $"Median {sorted[count / 2]:F2} ms, p95 {sorted[count * 95 / 100]:F2} ms, steady p95 {steady[171]:F2} ms, " +
                $"p99 {sorted[count * 99 / 100]:F2} ms, worst {sorted[^1]:F2} ms. Startup and switches {string.Join(", ", startup.Select(x => x.ToString("F0")))} ms.");
        }
        finally
        {
            await session.CancelAsync();
            try { await viewing; } catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
    }
}
