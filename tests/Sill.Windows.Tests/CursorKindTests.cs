using System.Text.Json;
using Sill.Windows.Desktop;
using Sill.Windows.Host;
using Sill.Windows.Protocol;
using Sill.Windows.Video;
using Sill.Windows.Viewer;

namespace Sill.Windows.Tests;

internal static class CursorKindTests
{
    internal static async Task RunAsync()
    {
        Check((byte)MessageKind.CursorKind == 50, "stock cursor hint wire number");
        foreach (int id in DesktopCursorClass.StandardIds.ToArray())
            Check(DesktopCursorClass.IsStandard(id + 1000, value => value + 1000), "documented standard cursor resource " + id);
        Check(!DesktopCursorClass.IsStandard(0, _ => 0) && !DesktopCursorClass.IsStandard(42, _ => 0) &&
            !DesktopCursorClass.IsStandard(42, id => id), "unknown and unavailable cursor handles remain custom");
        await WirePairAsync();
        await EvictionAsync();
        await PrivacyAsync();
        await SourceScopeAsync();
        await BackpressureAsync();
        Console.WriteLine("PASS stock cursor hints, unchanged PNGs, standard cursor classification, paired asset eviction, privacy and frame ordering.");
    }

    private static async Task WirePairAsync()
    {
        byte[] shape = Shape(1);
        using var stream = new RecordingStream();
        await Wire.WriteCursorAsync(stream, shape, false, default, 123.5);
        Check(stream.Writes.Count == 1, "hint and shape use one stream write");
        stream.Position = 0;
        var hint = await Wire.ReadAsync(stream, 4096, default);
        var png = await Wire.ReadAsync(stream, 4096, default);
        using var hintJson = JsonDocument.Parse(hint!.Payload);
        Check(hint is { Kind: MessageKind.CursorKind, Timestamp: 123.5, IsKeyframe: false } &&
            hintJson.RootElement.GetProperty("standard").GetBoolean() == false &&
            png is { Kind: MessageKind.CursorShape, Timestamp: 123.5, IsKeyframe: false } && png.Payload.SequenceEqual(shape),
            "stock JSON hint immediately precedes unchanged kind 14 with the same timestamp");
        Check(ViewerCommands.Cursor(png!.Payload) is { HotspotX: 2, HotspotY: 3, Width: 16, Height: 24 },
            "legacy cursor reader still parses the PNG after skipping kind 50");
        Check(await Wire.ReadAsync(stream, 4096, default) is null, "cursor pair has exactly two wire messages");
    }

    private static async Task EvictionAsync()
    {
        using var outbox = new SessionOutbox();
        for (byte i = 0; i < 40; i++) outbox.AddCursorShape(Shape(i), i % 2 == 0);
        using var stream = new RecordingStream();
        await Drain(outbox, stream);
        Check(stream.Writes.Count == 32, "each retained cursor pair is one bounded asset unit");
        stream.Position = 0;
        for (byte i = 8; i < 40; i++) await CheckPair(stream, i, i % 2 == 0);
        Check(stream.Position == stream.Length, "eviction leaves no orphan hint or shape");
    }

    private static async Task PrivacyAsync()
    {
        using var outbox = new SessionOutbox();
        outbox.AddCursorShape(Shape(1), false);
        outbox.ClearAssets();
        outbox.AddCursorShape(Shape(2), true);
        using var stream = new RecordingStream();
        await Drain(outbox, stream, allowVideo: () => false);
        Check(stream.Length == 0, "privacy lock withholds the complete pair");
        outbox.AddCursorShape(Shape(3), false);
        await Drain(outbox, stream, allowAsset: message => message.Kind != MessageKind.CursorShape);
        Check(stream.Length == 0, "active-source filtering withholds the hint with its shape");
        outbox.AddCursorShape(Shape(4), false);
        outbox.ClearAssets();
        outbox.AddCursorShape(Shape(5), true);
        await Drain(outbox, stream);
        stream.Position = 0;
        await CheckPair(stream, 5, true);
        Check(stream.Position == stream.Length, "source invalidation clears both members before a new cursor");
    }

    private static async Task BackpressureAsync()
    {
        using var outbox = new SessionOutbox();
        using var stream = new BlockingStream();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        outbox.AddCursorShape(Shape(200), false);
        var writing = outbox.WriteAsync(stream, () => true, () => true, stop.Token);
        await stream.Blocked.Task.WaitAsync(stop.Token);
        for (byte i = 0; i < 40; i++) outbox.AddCursorShape(Shape(i), i % 2 == 0);
        Check(outbox.Add(MessageKind.Tick, [0x55]), "control can enter during cursor backpressure");
        outbox.AddFrame(new EncodedVideoFrame([0xfa], true, 1, [0xef]));
        stream.Release.TrySetResult();
        await Task.WhenAll(stream.FrameWritten.Task, stream.LastCursorWritten.Task).WaitAsync(stop.Token);
        await stop.CancelAsync();
        await Canceled(writing);
        stream.Position = 0;
        await CheckPair(stream, 200, false);
        Check((await Wire.ReadAsync(stream, 4096, default))?.Kind == MessageKind.Tick,
            "control runs after a complete in-flight cursor pair");
        Check((await Wire.ReadAsync(stream, 4096, default))?.Kind == MessageKind.ParameterSets &&
            (await Wire.ReadAsync(stream, 4096, default))?.Kind == MessageKind.Frame,
            "video follows the complete in-flight cursor pair without waiting for the queued images");
        for (byte i = 8; i < 40; i++) await CheckPair(stream, i, i % 2 == 0);
        Check(stream.Position == stream.Length, "backpressure emits no stale cursor members");
    }

    private static async Task SourceScopeAsync()
    {
        var window = new InputTarget(new(-900, 100, 400, 300), 42);
        var cursor = new DesktopCursorSnapshot(100, new(-700, 250));
        nint hitRoot = 42;
        bool shown = true;
        int reads = 0, guards = 0;
        bool Allowed(DesktopCursorSnapshot sample)
        {
            guards++;
            return DesktopCursorScope.Allows(window, sample, _ => hitRoot, _ => shown);
        }
        bool Read(nint previous, DesktopCursorSnapshot sample)
        {
            if (!DesktopCursorScope.ShouldRead(previous, sample, Allowed)) return false;
            reads++;
            return true;
        }
        Check(Read(0, cursor), "a cursor over the visible shared window or its child permits bitmap reading");
        hitRoot = 900;
        Check(!Read(0, cursor) && reads == 1, "an overlay blocks bitmap reading even within the shared rectangle");
        hitRoot = 42;
        shown = false;
        Check(!Read(0, cursor) && reads == 1, "hidden and minimized sources block bitmap reading");
        shown = true;
        Check(!Read(0, cursor with { Position = new(-500, 250) }) &&
            !Read(0, cursor with { Position = new(-700, 400) }) &&
            !Read(0, cursor with { Position = new(-901, 250) }) && reads == 1,
            "cursor bounds exclude other windows and the right and bottom edges");
        int previousGuards = guards;
        Check(!Read(cursor.Handle, cursor) && guards == previousGuards + 1,
            "unchanged handles still check whether the cursor left the source");
        Check(Read(0, cursor) && reads == 2, "resetting the remembered handle resumes the same shape on re-entry");
        var monitor = new InputTarget(new(-1920, -1080, 1920, 1080));
        Check(DesktopCursorScope.Allows(monitor, new(100, new(-1920, -1080))) &&
            !DesktopCursorScope.Allows(monitor, new(100, new(0, 0))), "desktop cursor sampling stays on the selected monitor");

        InputTarget? currentTarget = window;
        DesktopCursorSnapshot? currentCursor = cursor;
        bool CanSend() => DesktopCursorScope.Matches(window, cursor.Handle, currentTarget, currentCursor, _ => hitRoot, _ => shown);
        using var outbox = new SessionOutbox();
        using var stream = new RecordingStream();
        outbox.AddCursorShape(Shape(10), false, CanSend);
        await Drain(outbox, stream);
        byte[] lastValid = stream.ToArray();
        outbox.AddCursorShape(Shape(11), false, CanSend);
        hitRoot = 900;
        await Drain(outbox, stream);
        Check(stream.ToArray().SequenceEqual(lastValid), "flush rejects a newly occluding app and preserves the last valid shared shape");
        hitRoot = 42;
        outbox.AddCursorShape(Shape(12), true, CanSend);
        currentCursor = cursor with { Position = new(100, 100) };
        await Drain(outbox, stream);
        Check(stream.ToArray().SequenceEqual(lastValid), "leaving the selected source suppresses both queued cursor members");
        currentCursor = cursor;
        outbox.AddCursorShape(Shape(13), false, CanSend);
        currentTarget = window with { WindowHandle = 900 };
        await Drain(outbox, stream);
        Check(stream.ToArray().SequenceEqual(lastValid), "changing the selected window suppresses its queued cursor");
        currentTarget = window;
        outbox.AddCursorShape(Shape(14), false, CanSend);
        currentCursor = cursor with { Handle = 200 };
        await Drain(outbox, stream);
        Check(stream.ToArray().SequenceEqual(lastValid), "replacing the global cursor cannot publish the captured app shape late");
        currentCursor = cursor;
        outbox.AddCursorShape(Shape(15), false, CanSend);
        await Drain(outbox, stream);
        stream.Position = 0;
        await CheckPair(stream, 10, false);
        await CheckPair(stream, 15, false);
        Check(stream.Position == stream.Length, "valid source re-entry resumes hints and PNGs together");
    }

    private static byte[] Shape(byte id) => DesktopImages.CursorPayload(2, 3, 16, 24, [137, 80, 78, 71, id]);

    private static async Task CheckPair(Stream stream, byte id, bool standard)
    {
        var hint = await Wire.ReadAsync(stream, 4096, default);
        var shape = await Wire.ReadAsync(stream, 4096, default);
        Check(hint?.Kind == MessageKind.CursorKind && shape?.Kind == MessageKind.CursorShape &&
            shape.Payload.SequenceEqual(Shape(id)), "cursor members retain their order and image identity");
        using var json = JsonDocument.Parse(hint!.Payload);
        Check(json.RootElement.EnumerateObject().Count() == 1 &&
            json.RootElement.GetProperty("standard").GetBoolean() == standard, "cursor classification belongs to the following PNG");
    }

    private static async Task Drain(SessionOutbox outbox, Stream stream, Func<bool>? allowVideo = null,
        Func<WireMessage, bool>? allowAsset = null)
    {
        using var stop = new CancellationTokenSource();
        var writing = outbox.WriteAsync(stream, allowVideo ?? (() => true), () => true, stop.Token, allowAsset);
        await stop.CancelAsync();
        await Canceled(writing);
    }

    private static async Task Canceled(Task task)
    {
        try { await task; }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("Cursor writer did not stop.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Cursor test failed: " + message);
    }

    private class RecordingStream : MemoryStream
    {
        internal readonly List<byte[]> Writes = [];
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Writes.Add(buffer.ToArray());
            return base.WriteAsync(buffer, cancellationToken);
        }
    }

    private sealed class BlockingStream : RecordingStream
    {
        internal readonly TaskCompletionSource Blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource FrameWritten = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource LastCursorWritten = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool started;
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!started)
            {
                started = true;
                Blocked.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            await base.WriteAsync(buffer, cancellationToken);
            if (buffer.Length == 1 && buffer.Span[0] == 0xfa) FrameWritten.TrySetResult();
            if (buffer.Length > 1 && buffer.Span[0] == (byte)MessageKind.CursorKind && buffer.Span[^1] == 39)
                LastCursorWritten.TrySetResult();
        }
    }
}
