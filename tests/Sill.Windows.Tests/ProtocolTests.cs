using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Sill.Windows.Host;
using Sill.Windows.Protocol;
using Sill.Windows.Video;
using Sill.Windows.Viewer;
using Sill.Windows.Desktop;

namespace Sill.Windows.Tests;

internal static class ProtocolTests
{
    internal static async Task RunAsync()
    {
        using var stream = new MemoryStream();
        await Wire.WriteAsync(stream, MessageKind.Frame, new byte[] { 0xff, 0x70 }, default, 1.25, keyframe: true);
        Check(stream.ToArray().SequenceEqual(Convert.FromHexString("013FF40000000000000100000002FF70")), "Swift v1 header layout");
        stream.Position = 0;
        var read = await Wire.ReadAsync(stream, 2, default);
        Check(read?.Kind == MessageKind.Frame && read.Timestamp == 1.25 && read.IsKeyframe && read.Payload.SequenceEqual(new byte[] { 0xff, 0x70 }), "read frame");
        Check(await Wire.ReadAsync(stream, 2, default) is null, "clean EOF");
        stream.Position = 0;
        await Throws<InvalidDataException>(() => Wire.ReadAsync(stream, 1, default));
        using var truncated = new MemoryStream(stream.ToArray()[..^1]);
        await Throws<EndOfStreamException>(() => Wire.ReadAsync(truncated, 2, default));
        using var partialHeader = new MemoryStream([2, 0, 0]);
        await Throws<EndOfStreamException>(() => Wire.ReadAsync(partialHeader, 100, default));
        byte[] unknown = new byte[Wire.HeaderLength];
        unknown[0] = 200;
        using var extension = new MemoryStream(unknown);
        Check((byte)(await Wire.ReadAsync(extension, 0, default))!.Kind == 200, "skip an unknown message kind");
        BinaryPrimitives.WriteUInt32BigEndian(unknown.AsSpan(10), uint.MaxValue);
        using var oversized = new MemoryStream(unknown);
        await Throws<InvalidDataException>(() => Wire.ReadAsync(oversized, Wire.MaxClientPayload, default));
        await AppleExtensionsAsync();

        var source = SourceChoice.Parse("""{"window":{"_0":4294967295}}"""u8.ToArray());
        Check(source == new SourceChoice(SourceKind.Window, uint.MaxValue), "unsigned Swift enum associated value");
        Check(Encoding.UTF8.GetString(Wire.Encode(source.GetValueOrDefault().ToWire())) == """{"window":{"_0":4294967295}}""", "Swift enum encoding");
        foreach (string invalid in new[] { "{}", "null", "[]", "[1]", "{", "{\"window\":{\"_0\":-1}}", "{\"window\":{\"_0\":\"1\"}}", "{\"desktop\":{},\"none\":{}}" })
            Check(SourceChoice.Parse(Encoding.UTF8.GetBytes(invalid)) is null, "invalid source selection");
        Check(Wire.Decode<Viewport>("""{"width":1,"height":16384,"scale":4}"""u8) is { IsValid: true }, "viewport edge");
        Check(Wire.Decode<Viewport>("""{"width":0,"height":16384,"scale":4}"""u8) is { IsValid: false }, "viewport out of bounds");
        Check(Wire.Decode<Viewport>("""{"width":900,"height":600,"room":{"width":900,"height":16385}}"""u8) is { IsValid: false },
            "invalid full screen room rejects the entire viewport");
        Check(Wire.Decode<Viewport>("""{"width":900,"height":600,"room":{"width":900,"height":700},"fps":120,"screen":{"hz":120}}"""u8)
            is { IsValid: true, Fps: 120 }, "optional screen refresh rate leaves the requested frame rate intact");
        Check(Wire.Decode<InputKey>(Wire.Decode<JsonElement>("""{"hidUsage":-1,"down":true,"modifiers":0}"""u8)) is null, "invalid HID value");
        Check(Wire.Decode<AppRequest>("""{"bundleID":"generic.app"}"""u8)?.BundleID == "generic.app", "app identifier capitalization");
        var hevc = HevcConfiguration.Parse([4, 3, 0, 2, 64, 1, 0, 2, 66, 1, 0, 2, 68, 1]);
        Check(hevc?.AnnexB.Length == 18, "parameter sets restore");
        Check(hevc!.TryReadFrame([0, 0, 0, 3, 0x26, 1, 0xaf], true, out var annexB) &&
            annexB.SequenceEqual(new byte[] { 0, 0, 0, 1, 0x26, 1, 0xaf }), "reverse HEVC framing");
        Check(!hevc.TryReadFrame([0, 0, 0, 10, 1, 2], false, out _), "oversized NAL rejection");
        Check(HevcConfiguration.Parse([4, 3, 0, 2, 64, 1, 0, 2, 66, 1, 0, 2, 70, 1]) is null, "missing PPS rejection");
        await OutboxAsync();
        await VideoBurstAsync();
        await ImageAssetsAsync();
    }

    private static async Task AppleExtensionsAsync()
    {
        using var stream = new MemoryStream();
        byte[] kinds = [46, 48, 51, 54, 55, 56, 58, 62, 63, 64, 65];
        foreach (byte kind in kinds)
            await Wire.WriteAsync(stream, (MessageKind)kind, new byte[16385], default);
        double[] times = [double.NaN, double.PositiveInfinity, double.NegativeInfinity, 1e11, -1e11, 1.25];
        foreach (double time in times)
            await Wire.WriteAsync(stream, MessageKind.Frame, new byte[] { 42 }, default, time);
        stream.Position = 0;
        foreach (byte kind in kinds)
        {
            var ignored = await Wire.ReadAsync(stream, Wire.MaxClientPayload, default);
            Check(ignored is { Payload.Length: 0 } && (byte)ignored.Kind == kind, "unsupported Apple extension drained");
        }
        foreach (double time in times)
        {
            var frame = await Wire.ReadAsync(stream, Wire.MaxClientPayload, default);
            Check(frame is { Kind: MessageKind.Frame, Payload: [42] } && frame.Timestamp == (time == 1.25 ? time : 0),
                "Apple timestamp bounds and stream alignment after extensions");
        }
        using var shortExtension = new MemoryStream(stream.ToArray()[..(Wire.HeaderLength + 16384)]);
        await Throws<EndOfStreamException>(() => Wire.ReadAsync(shortExtension, Wire.MaxClientPayload, default));
        var hello = Wire.Decode<DeviceHello>("""{"protocol":1,"audio":["aac-eld"],"files":1,"soundRests":1,"camera":1,"sync":2,"desktopPick":1,"gamepads":1,"stats":1,"textFocus":1,"connectionTest":1}"""u8);
        Check(hello is { Protocol: 1, Files: 1, Audio: ["aac-eld"], SupportsHlg: false, VideoCapabilities: null },
            "Apple hello extensions leave the stock media and file negotiation unchanged");
    }

    private static async Task ImageAssetsAsync()
    {
        byte[] sample = [1, 2, 3];
        Check(ViewerCommands.Thumbnail(DesktopImages.ThumbnailPayload(uint.MaxValue, sample)) is { Id: "4294967295" } thumbnail && thumbnail.Image.SequenceEqual(sample), "thumbnail wire layout");
        Check(ViewerCommands.AppIcon(DesktopImages.IconPayload("sample.app", sample)) is { Id: "sample.app" } icon && icon.Image.SequenceEqual(sample), "icon wire layout");
        Check(ViewerCommands.Cursor(DesktopImages.CursorPayload(2, 3, 16, 24, sample)) is { HotspotX: 2, HotspotY: 3, Width: 16, Height: 24 }, "cursor wire layout");
        nint standardIcon = LoadIcon(0, (nint)32512);
        Check(standardIcon != 0, "standard test icon available");
        var png = await DesktopImages.DrawIconAsync(standardIcon, 32, 32);
        Check(png is { Length: > 8 } && png.AsSpan(0, 8).SequenceEqual(Convert.FromHexString("89504E470D0A1A0A")), "system icon encoded as PNG");

        using var outbox = new SessionOutbox();
        using var output = new MemoryStream();
        using var stop = new CancellationTokenSource();
        for (byte i = 0; i < 40; i++) outbox.AddAsset(MessageKind.Thumbnail, [i]);
        var writing = outbox.WriteAsync(output, () => true, () => true, stop.Token);
        await stop.CancelAsync();
        await Throws<OperationCanceledException>(() => writing);
        output.Position = 0;
        for (byte i = 8; i < 40; i++) Check((await Wire.ReadAsync(output, 10, default))?.Payload.SequenceEqual(new byte[] { i }) == true, "asset queue retains newest bounded items");
        Check(output.Position == output.Length, "asset queue limit");

        using var blocked = new SessionOutbox();
        using var withheld = new MemoryStream();
        using var cancel = new CancellationTokenSource();
        blocked.AddAsset(MessageKind.AppIcon, [1]);
        blocked.ClearAssets();
        blocked.AddAsset(MessageKind.Thumbnail, [2]);
        blocked.AddAsset(MessageKind.CursorShape, [3]);
        var withheldTask = blocked.WriteAsync(withheld, () => false, () => true, cancel.Token);
        await cancel.CancelAsync();
        await Throws<OperationCanceledException>(() => withheldTask);
        Check(withheld.Length == 0, "assets withheld when desktop unavailable");

        using var selected = new SessionOutbox();
        using var filtered = new MemoryStream();
        using var end = new CancellationTokenSource();
        selected.AddAsset(MessageKind.CursorShape, [1]);
        selected.AddAsset(MessageKind.AppIcon, [2]);
        var filteredTask = selected.WriteAsync(filtered, () => true, () => true, end.Token, message => message.Kind != MessageKind.CursorShape);
        await end.CancelAsync();
        await Throws<OperationCanceledException>(() => filteredTask);
        filtered.Position = 0;
        Check((await Wire.ReadAsync(filtered, 10, default)) is { Kind: MessageKind.AppIcon }, "cursor requires active source");
        Check(filtered.Position == filtered.Length, "only allowed asset sent");

        using var slowQueue = new SessionOutbox();
        using var slow = new SlowStream();
        using var stopSlow = new CancellationTokenSource();
        slowQueue.AddAsset(MessageKind.Thumbnail, [100]);
        var slowTask = slowQueue.WriteAsync(slow, () => true, () => true, stopSlow.Token);
        await slow.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (byte i = 0; i < 40; i++) slowQueue.AddAsset(MessageKind.Thumbnail, [i]);
        Check(slowQueue.Add(MessageKind.Tick, [99]), "control accepted during asset backpressure");
        slow.Release.TrySetResult();
        await slow.Complete.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await stopSlow.CancelAsync();
        await Throws<OperationCanceledException>(() => slowTask);
        slow.Position = 0;
        Check((await Wire.ReadAsync(slow, 10, default))?.Payload.SequenceEqual(new byte[] { 100 }) == true, "in-flight asset completes");
        Check((await Wire.ReadAsync(slow, 10, default))?.Kind == MessageKind.Tick, "control precedes queued assets");
        for (byte i = 8; i < 40; i++) Check((await Wire.ReadAsync(slow, 10, default))?.Payload.SequenceEqual(new byte[] { i }) == true, "slow reader keeps bounded newest assets");
        Check(slow.Position == slow.Length, "slow reader received no extra assets");
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "LoadIconW")]
    private static extern nint LoadIcon(nint instance, nint name);

    private sealed class SlowStream : MemoryStream
    {
        internal TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Complete { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int writes;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref writes) == 1)
            {
                Blocked.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            await base.WriteAsync(buffer, cancellationToken);
            if (writes == 68) Complete.TrySetResult();
        }
    }

    private static async Task OutboxAsync()
    {
        using var outbox = new SessionOutbox();
        using var stream = new MemoryStream();
        using var stop = new CancellationTokenSource();
        outbox.AddFrame(new EncodedVideoFrame([1], false, 1, null));
        outbox.AddFrame(new EncodedVideoFrame([2], true, 2, [20]));
        outbox.AddFrame(new EncodedVideoFrame([3], false, 3, null));
        outbox.AddFrame(new EncodedVideoFrame([4], false, 4, null));
        outbox.AddFrame(new EncodedVideoFrame([5], true, 5, [50]));
        outbox.Add(MessageKind.WindowList, [99], containsDesktopData: true);
        outbox.Add(MessageKind.AppList, [98], containsDesktopData: true);
        outbox.Add(MessageKind.MacMenu, [97]);
        outbox.ClearDesktopData();
        outbox.Add(MessageKind.WindowList, [90]);
        outbox.Add(MessageKind.Clipboard, [91]);
        outbox.ClearClipboard();
        for (int i = 0; i < 31; i++) Check(outbox.Add(MessageKind.Tick, []), "bounded control slot");
        Check(!outbox.Add(MessageKind.Tick, []), "full control queue signals overload");
        var writing = outbox.WriteAsync(stream, () => true, () => true, stop.Token);
        await stop.CancelAsync();
        await Throws<OperationCanceledException>(() => writing);
        stream.Position = 0;
        Check((await Wire.ReadAsync(stream, 10, default))?.Kind == MessageKind.WindowList, "control priority");
        for (int i = 0; i < 31; i++) Check((await Wire.ReadAsync(stream, 10, default))?.Kind == MessageKind.Tick, "control order");
        Check((await Wire.ReadAsync(stream, 10, default))?.Payload.SequenceEqual(new byte[] { 50 }) == true, "fresh keyframe parameter sets");
        Check((await Wire.ReadAsync(stream, 10, default))?.Payload.SequenceEqual(new byte[] { 5 }) == true, "drop stale delta sequence after backpressure");
    }

    private static async Task VideoBurstAsync()
    {
        using var outbox = new SessionOutbox();
        outbox.AddFrame(new([1], true, 1, [100]));
        outbox.AddFrame(new([2], false, 2, null));
        outbox.AddFrame(new([3], false, 3, null));
        Check((await DrainAsync()).SequenceEqual(new byte[] { 100, 1, 2, 3 }),
            "a brief writer delay preserves the keyframe and both dependent pictures");
        for (byte i = 4; i <= 18; i++) outbox.AddFrame(new([i], false, i, null));
        Check((await DrainAsync()).SequenceEqual(new byte[] { 4, 5, 6, 7 }),
            "a stalled writer keeps a bounded decodable prefix");
        outbox.AddFrame(new([19], false, 19, null));
        Check((await DrainAsync()).Count == 0, "a delta after overflow waits for a fresh keyframe");
        outbox.AddFrame(new([20], true, 20, [110]));
        outbox.AddFrame(new([21], false, 21, null));
        outbox.ClearFrame();
        outbox.AddFrame(new([22], false, 22, null));
        Check((await DrainAsync()).Count == 0, "changing source clears the entire queued dependency chain");
        outbox.AddFrame(new([23], true, 23, [111]));
        outbox.AddFrame(new([24], false, 24, null));
        Check((await DrainAsync()).SequenceEqual(new byte[] { 111, 23, 24 }), "video recovers at the next configured keyframe");

        async Task<List<byte>> DrainAsync()
        {
            using var bytes = new MemoryStream();
            using var stop = new CancellationTokenSource();
            var write = outbox.WriteAsync(bytes, () => true, () => true, stop.Token);
            await stop.CancelAsync();
            await Throws<OperationCanceledException>(() => write);
            bytes.Position = 0;
            var packets = new List<byte>();
            while (await Wire.ReadAsync(bytes, 1024, default) is { } message) packets.Add(message.Payload.Single());
            return packets;
        }
    }

    internal static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException("Test failed: " + message);
    }

    internal static async Task Throws<T>(Func<Task> call) where T : Exception
    {
        try { await call(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name + ".");
    }
}
