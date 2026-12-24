using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Sill.Windows.Host;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Viewer;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class HostViewerTests
{
    internal static void RunProtocolChecks()
    {
        var legacy = Wire.Decode<RemoteCatalog>("""{"macName":"Test host","windows":[],"active":{"none":{}}}"""u8);
        Check(legacy is { IsValid: true, Clipboard: null, DesktopDisplays: null, AllowsInput: true }, "older host catalog stays compatible");
        var modern = Wire.Decode<RemoteCatalog>("""
            {"macName":"Test host","windows":[{"id":7,"title":"Document","appName":"Editor","bundleID":"sample.editor","width":900,"height":600}],
            "active":{"window":{"_0":7}},"desktopDisplays":3,"desktopDisplay":2,"desktopDisplayNames":["Primary","Second","Virtual"],
            "desktopVirtual":3,"hostVersion":"0.6.0","protocol":1,"gestures":1,"clipboard":1,"keyRepeat":1,"locked":true,"offConsole":true,"offConsoleView":true,"future":true}
            """u8);
        Check(modern is { IsValid: true, DesktopDisplay: 2, DesktopVirtual: 3, Clipboard: 1, AllowsInput: false } &&
            modern.Windows.Single().BundleID == "sample.editor", "current catalog fields and read-only console state");
        var labels = WindowPreviewLabels.From(new RemoteWindow(7, "Quarterly plan", "Editor"));
        Check(labels is { AppName: "Editor", WindowTitle: "Quarterly plan" } && labels.SelectorText == "Editor: Quarterly plan",
            "visual window previews and source selector share app and window labels");
        var cleanedLabels = WindowPreviewLabels.From(new RemoteWindow(8, "\u0001", " \u0002 "));
        Check(cleanedLabels is { AppName: "App", WindowTitle: "Window" }, "empty or unsafe preview labels use readable fallbacks");
        var activeWindow = new SourceChoice(SourceKind.Window, 7);
        Check(!ViewerWindow.NeedsPreviewSourceChange(activeWindow, activeWindow) &&
            ViewerWindow.NeedsPreviewSourceChange(activeWindow, new SourceChoice(SourceKind.Window, 8)),
            "selecting the active preview is a no-op while choosing another window changes source");
        Check(Wire.Decode<RemoteCatalog>("""{"macName":"Test host","windows":null,"active":{"none":{}}}"""u8) is { IsValid: false },
            "null catalog windows rejected");
        Check(SourceChoice.Parse(ViewerCommands.SelectSource(new(SourceKind.Desktop)).Payload) == new SourceChoice(SourceKind.Desktop), "viewer source selection encoding");
        Check(ViewerCommands.NextDisplay().Payload.Length == 0 &&
            Wire.Decode<DisplayRequest>(ViewerCommands.NextDisplay(2).Payload)?.Number == 2, "desktop cycle and direct display selection");
        var viewport = Wire.Decode<JsonElement>(ViewerCommands.Viewport(new(800, 600, 60, true)).Payload);
        Check(viewport.GetProperty("localCursor").GetBoolean() && !viewport.TryGetProperty("scale", out _), "viewport cursor and optional text scale");
        var running = Wire.Decode<RemoteRunningStream>(Wire.Encode(new { width = 1280, height = 720, fps = 60, mbps = 20 }))!;
        Check(running.BitDepth is null && running.FormatLabel(null) == "HEVC" &&
            running.FormatLabel(new(1280, 720, 10, false)) == "HEVC 10-bit 4:2:0" &&
            (running with { BitDepth = 10 }).FormatLabel(new(1280, 720, 8, true)) == "HEVC 8-bit 4:4:4",
            "omitted stream details stay unknown and each current picture overrides stale host telemetry");
        Check(ViewerViewportSchedule.RequestedFps(0, 165, false, false) == 120 &&
            ViewerViewportSchedule.RequestedFps(0, 90, false, false) == 90 &&
            ViewerViewportSchedule.RequestedFps(0, 120, true, false) == 60 &&
            ViewerViewportSchedule.RequestedFps(0, 144, false, true) == 60 &&
            ViewerViewportSchedule.RequestedFps(0, 48, true, false) == 48 &&
            ViewerViewportSchedule.RequestedFps(0, null, false, false) == 60 &&
            ViewerViewportSchedule.RequestedFps(1, 120, false, false) == 60 &&
            ViewerViewportSchedule.RequestedFps(2, 60, true, false) == 120 &&
            ViewerViewportSchedule.RequestedFps(3, 120, false, false) == 30,
            "automatic refresh follows monitor, route and energy saver, explicit frame rates stay independent");
        foreach (int hz in new[] { 0, 23, 24, 60, 144, 1000, 1001 })
        {
            var screen = Wire.Decode<JsonElement>(ViewerCommands.Viewport(new(800, 600, 30,
                Screen: new(1920, 1080, 1.25, Hz: hz))).Payload).GetProperty("screen");
            Check(hz is >= 24 and <= 1000 ? screen.GetProperty("hz").GetInt32() == hz : !screen.TryGetProperty("hz", out _),
                "monitor refresh metadata is independent from the requested stream rate");
        }
        Reject(() => ViewerCommands.Viewport(new(double.NaN, 600)), "non-finite viewport rejected");
        Reject(() => ViewerCommands.Viewport(new(800, 600, Scale: double.NaN)), "non-finite text scale rejected");
        var resized = Wire.Decode<JsonElement>(ViewerCommands.Viewport(new(900, 600, Scale: 1.5,
            Room: new(1000, 700), Screen: new(2560, 1440, 1.5))).Payload);
        Check(resized.GetProperty("room").GetProperty("width").GetInt32() == 1000 &&
            resized.GetProperty("screen").GetProperty("pixelWidth").GetInt32() == 2560 &&
            resized.GetProperty("screen").GetProperty("phone").GetBoolean() == false, "viewport DIP room and monitor facts match Swift");
        Reject(() => ViewerCommands.Viewport(new(900, 600, Room: new(double.NaN, 700))), "invalid room refuses the viewport");
        Check(!Wire.Decode<JsonElement>(ViewerCommands.Viewport(new(900, 600, Screen: new(0, 100, 1))).Payload)
            .TryGetProperty("screen", out _), "invalid screen metadata omitted as on upstream host");
        Reject(() => ViewerCommands.Pointer("move", -0.1, 0.5), "pointer outside frame rejected");
        Reject(() => ViewerCommands.Window(1, "maximize"), "unsupported window action rejected");
        Reject(() => ViewerCommands.Clipboard(new string('x', 256 * 1024 + 1)), "oversized clipboard rejected");
        Reject(() => ViewerCommands.Clipboard(new string('\0', 200_000)), "JSON-expanded clipboard limit enforced");
        Check(Wire.Decode<JsonElement>(ViewerCommands.Key(4, true, 1UL << 20).Payload).GetProperty("key").GetProperty("hidUsage").GetInt32() == 4,
            "USB HID key encoding");
        Check(Wire.Decode<JsonElement>(ViewerCommands.Pointer("leftDown", 0.5, 0.75).Payload).GetProperty("pointer").GetProperty("_0").GetString() == "leftDown",
            "Swift pointer associated value encoding");
        Check(Wire.Decode<JsonElement>(ViewerCommands.Text("Text").Payload).GetProperty("text").GetProperty("_0").GetString() == "Text",
            "Swift text associated value encoding");

        int apps = 0, clipboard = 0, pointers = 0;
        RemoteHostSettings? settings = null;
        RemoteMenu? menu = null;
        RemoteGoodbye? goodbye = null;
        var callbacks = new ViewerCallbacks(Settings: value => settings = value, Apps: value => apps += value.Length,
            Menu: value => menu = value, Clipboard: _ => clipboard++, Pointer: _ => pointers++, Goodbye: value => goodbye = value);
        Dispatch(MessageKind.HostSettings, """{"settings":{"maxFPS":120,"bitrate":8000000,"captureScale":2,"prioritizeSpeed":true,"virtualDisplay":false,"virtualDesktop":true},"persistent":true,"softwareEncoder":false,"virtualDisplayAvailable":true,"answering":23,"future":{}}""");
        Check(settings is { Answering: 23, Persistent: true, Settings.MaxFPS: 120, Settings.VirtualDesktop: true, Settings.SendAudio: null }, "settings extension fields and acknowledgment token");
        Dispatch(MessageKind.AppList, """[{"name":"Editor","bundleID":"sample.editor"}]""");
        Dispatch(MessageKind.AppList, "[null]");
        Dispatch(MessageKind.MacMenu, """{"version":8,"answering":42,"menu":"1","items":[{"id":"1.0","title":"Save","enabled":true,"key":"Ctrl+S"}]}""");
        Check(apps == 1 && menu is { Version: 8, Answering: 42 } && menu.Items?.Single().Title == "Save", "app list and versioned menu reply");
        Dispatch(MessageKind.Clipboard, """{"text":"Copied text"}""");
        Dispatch(MessageKind.Clipboard, """{"image":"AA=="}""");
        Dispatch(MessageKind.MacPointer, """{"inside":true,"x":0.4,"y":0.2,"seen":2}""");
        Dispatch(MessageKind.MacPointer, """{"inside":true,"x":2,"y":0.2}""");
        Dispatch(MessageKind.Goodbye, """{"reason":"update","message":"Update the viewer.","reconnect":false}""");
        ViewerClient.Dispatch(new((MessageKind)200, 0, false, []), callbacks);
        Check(clipboard == 1 && pointers == 1 && goodbye is { Reconnect: false, Reason: "update" }, "clipboard generation, pointer bounds, extensions, and goodbye");
        Check(ViewerCommands.Thumbnail([0, 0, 0, 7, 0xff]) is { Id: "7" } && ViewerCommands.Thumbnail([0, 0, 0, 7]) is null, "thumbnail unsigned identifier prefix");
        Check(ViewerCommands.AppIcon([0, 2, 0xc3, 0x28, 1]) is null, "malformed UTF-8 icon identifier rejected");
        byte[] cursor = new byte[17];
        BinaryPrimitives.WriteSingleBigEndian(cursor.AsSpan(8), 16);
        BinaryPrimitives.WriteSingleBigEndian(cursor.AsSpan(12), 16);
        Check(ViewerCommands.Cursor(cursor) is { Width: 16, Height: 16 }, "cursor floating-point prefix");
        BinaryPrimitives.WriteSingleBigEndian(cursor.AsSpan(8), float.NaN);
        Check(ViewerCommands.Cursor(cursor) is null, "non-finite cursor dimensions rejected");

        void Dispatch(MessageKind kind, string json) => ViewerClient.Dispatch(new(kind, 0, false, Encoding.UTF8.GetBytes(json)), callbacks);
        static void Reject(Action action, string label)
        {
            try { action(); }
            catch (ArgumentException) { return; }
            throw new Exception(label);
        }
    }

    internal static async Task RunAsync(string ffmpeg)
    {
        var state = Directory.CreateTempSubdirectory("sill-viewer-test-");
        try { await LoopbackAsync(ffmpeg, Path.Combine(state.FullName, "hosts.dpapi")); }
        finally { state.Delete(true); }
    }

    internal static async Task RunClipboardChecksAsync()
    {
        var saved = Directory.CreateTempSubdirectory("sill-clipboard-prefs-");
        try
        {
            string path = Path.Combine(saved.FullName, "hosts.dpapi");
            SecretFile.Write(path, Wire.Encode(new[]
            {
                new { address = "first.example.invalid", port = 7455, fingerprint = Enumerable.Repeat((byte)1, 32).ToArray() },
                new { address = "second.example.invalid", port = 7455, fingerprint = Enumerable.Repeat((byte)2, 32).ToArray() }
            }));
            using var identity = HostIdentity.CreateEphemeral();
            var preferences = new ViewerClient(identity, path, "");
            Check(!preferences.ClipboardEnabled("first.example.invalid", 7455) && !preferences.ClipboardImagesEnabled("first.example.invalid", 7455),
                "older pairing records require explicit opt-in for text and images");
            preferences.SetClipboardEnabled("first.example.invalid", 7455, true);
            preferences = new(identity, path, "");
            Check(preferences.ClipboardEnabled("first.example.invalid", 7455) && !preferences.ClipboardImagesEnabled("first.example.invalid", 7455) &&
                !preferences.ClipboardEnabled("second.example.invalid", 7455), "text opt-in belongs to one paired host");
            preferences.SetClipboardEnabled("first.example.invalid", 7455, true, true);
            preferences = new(identity, path, "");
            Check(preferences.ClipboardImagesEnabled("first.example.invalid", 7455) && !preferences.ClipboardImagesEnabled("second.example.invalid", 7455),
                "image sharing is saved separately for each peer");
            preferences.SetClipboardEnabled("first.example.invalid", 7455, true, false);
            preferences = new(identity, path, "");
            Check(preferences.ClipboardEnabled("first.example.invalid", 7455) && !preferences.ClipboardImagesEnabled("first.example.invalid", 7455),
                "disabling image clipboard preserves automatic text sharing");
            preferences.Forget("first.example.invalid", 7455);
            Check(!new ViewerClient(identity, path, "").ClipboardEnabled("first.example.invalid", 7455), "forget pairing removes clipboard opt-in");
        }
        finally { saved.Delete(true); }
        var board = new MemoryClipboard();
        var sent = new List<WireMessage>();
        var notices = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var gate = new object();
        string? hostText = null;
        var pasted = new List<string?>();
        bool acknowledge = true;
        TaskCompletionSource? nextClipboardSend = null;
        ViewerClipboardSync? sync = null;
        bool Send(WireMessage message)
        {
            // Exercise real framing and JSON with an isolated clipboard at each end.
            using var bytes = new MemoryStream();
            Wire.WriteAsync(bytes, message.Kind, message.Payload, default).AsTask().GetAwaiter().GetResult();
            bytes.Position = 0;
            var read = Wire.ReadAsync(bytes, Wire.MaxClientPayload, default).GetAwaiter().GetResult()!;
            lock (gate)
            {
                sent.Add(read);
                if (read.Kind == MessageKind.Clipboard && Wire.Decode<RemoteClipboard>(read.Payload)?.Text is { } text)
                {
                    hostText = text;
                    nextClipboardSend?.TrySetResult();
                }
                if (read.Kind == MessageKind.Input)
                {
                    var root = Wire.Decode<JsonElement>(read.Payload);
                    if (root.TryGetProperty("key", out var key) && Wire.Decode<InputKey>(key) is { HidUsage: 25, Down: true }) pasted.Add(hostText);
                }
            }
            if (read.Kind == MessageKind.Ping && read.Payload.Length == 16 && acknowledge) sync?.ReceivePong(read.Payload);
            return true;
        }
        sync = new(board, Send, notices.Enqueue, TimeSpan.FromMilliseconds(100), TimeSpan.Zero);
        await using (sync)
        {
            board.Copy("Text copied before sharing");
            sync.Configure(true, true, true);
            await sync.FlushAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Check(Snapshot().Count(message => message.Kind == MessageKind.Clipboard) == 1 && hostText is null,
                "opt-in subscribes without sending earlier clipboard text");
            board.Copy("Copied in Windows");
            await sync.FlushAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Check(hostText == "Copied in Windows", "new Windows copy is sent automatically with a receipt");
            int beforeRemote = TextCount();
            sync.Receive("Copied on host");
            await sync.FlushAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Check(board.Text == "Copied on host" && TextCount() == beforeRemote, "host copy writes Windows clipboard without an echo");
            board.Copy("Immediate Windows paste");
            Check(sync.TryQueue(ViewerCommands.Key(25, true, 0x100000)) && sync.TryQueue(ViewerCommands.Key(25, false)), "queue immediate paste pair");
            await sync.FlushAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Check(pasted.Last() == "Immediate Windows paste", "Ctrl+V sends current text before host paste without waiting for a polling tick");
            var all = Snapshot();
            int pasteIndex = Array.FindLastIndex(all, message => message.Kind == MessageKind.Input && Encoding.UTF8.GetString(message.Payload).Contains("\"down\":true", StringComparison.Ordinal));
            Check(pasteIndex >= 2 && all[pasteIndex - 1].Kind == MessageKind.Ping && all[pasteIndex - 2].Kind == MessageKind.Clipboard,
                "clipboard then receipt precede paste input on one ordered wire");

            acknowledge = false;
            int beforeFailedPaste = pasted.Count;
            board.Copy("Unacknowledged text");
            sync.TryQueue(ViewerCommands.Key(25, true, 0x100000));
            sync.TryQueue(ViewerCommands.Key(25, false));
            sync.TryQueue(ViewerCommands.Text("Later input"));
            await sync.FlushAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Check(pasted.Count == beforeFailedPaste && Snapshot().Any(message => message.Kind == MessageKind.Input && Encoding.UTF8.GetString(message.Payload).Contains("Later input", StringComparison.Ordinal)),
                "missing receipt drops paste keys and preserves later input order");
            nextClipboardSend = new(TaskCreationOptions.RunContinuationsAsynchronously);
            board.Copy("Paste interrupted by focus change");
            sync.TryQueue(ViewerCommands.Key(25, true, 0x100000));
            sync.TryQueue(ViewerCommands.Key(25, false));
            await nextClipboardSend.Task.WaitAsync(TimeSpan.FromSeconds(3));
            sync.Configure(true, true, false);
            await sync.FlushAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Check(pasted.Count == beforeFailedPaste, "focus loss or View only invalidates a paste waiting for its receipt");
            nextClipboardSend = null;
            sync.Configure(true, true, true);
            acknowledge = true;
            int reads = board.Reads, writes = board.Writes, texts = TextCount();
            sync.Configure(false, true, true);
            sync.Receive("Ignored after opt-out");
            board.Copy("Private local text");
            await sync.FlushAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Check(board.Reads == reads && board.Writes == writes && TextCount() == texts,
                "opt-out stops clipboard reads, writes, and transmissions");
            Check(Snapshot().Any(message => message.Kind == MessageKind.Clipboard && Wire.Decode<RemoteClipboard>(message.Payload)?.Stop == true), "opt-out sends stop");
            sync.Configure(true, false, true);
            await sync.FlushAsync().WaitAsync(TimeSpan.FromSeconds(3));
            sync.Receive("Ignored while locked");
            await sync.FlushAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Check(board.Reads == reads && board.Writes == writes && TextCount() == texts, "lock or missing capability gates all clipboard access");
            sync.Configure(true, true, true);
            await sync.FlushAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Check(TextCount() == texts, "unlock takes current clipboard as seen instead of sharing copies made while paused");
            board.Readable = false;
            board.Copy("Unavailable clipboard");
            sync.TryQueue(ViewerCommands.Key(25, true, 0x100000));
            sync.TryQueue(ViewerCommands.Key(25, false));
            await sync.FlushAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Check(pasted.Count == beforeFailedPaste, "clipboard read failure never pastes old host text");
            board.Readable = true;
            board.Writable = false;
            sync.Receive("Unavailable write");
            await sync.FlushAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Check(board.Text == "Unavailable clipboard", "failed clipboard write preserves local data");
            Check(!ViewerClipboardSync.ValidText("a\0b") && !ViewerClipboardSync.ValidText(new string('x', 262145)) &&
                !ViewerClipboardSync.ValidText(new string('\u0001', 200000)), "clipboard text and encoded payload limits");
        }
        int afterClose = Snapshot().Length;
        sync.Receive("Ignored after closing");
        Check(!sync.TryQueue(ViewerCommands.Key(25, true, 0x100000)) && Snapshot().Length == afterClose,
            "closed clipboard service accepts no new clipboard or input work");

        WireMessage[] Snapshot() { lock (gate) return sent.ToArray(); }
        int TextCount() => Snapshot().Count(message => message.Kind == MessageKind.Clipboard && Wire.Decode<RemoteClipboard>(message.Payload)?.Text is not null);
    }

    private sealed class MemoryClipboard : IViewerClipboard
    {
        private readonly object gate = new();
        private uint sequence;
        private string? text;
        internal int Reads, Writes;
        internal bool Readable = true, Writable = true;
        internal string? Text { get { lock (gate) return text; } }
        public uint SequenceNumber { get { lock (gate) return sequence; } }
        internal void Copy(string value) { lock (gate) { text = value; sequence++; } }
        public bool TryRead(out string? value) { lock (gate) { Reads++; value = text; return Readable; } }
        public bool TryWrite(string value) { lock (gate) { Writes++; if (!Writable) return false; text = value; sequence++; return true; } }
    }

    private static async Task LoopbackAsync(string ffmpeg, string pins)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var hostIdentity = HostIdentity.CreateEphemeral();
        using var viewerIdentity = HostIdentity.CreateEphemeral();
        using var pairing = new PairingManager(hostIdentity, null, "Test host");
        int port = 0;
        await using var host = new StreamHost("Test host", ffmpeg, true, () => hostIdentity.CreateSignedHostInfo("Test host", port));
        await using var listener = new LanServer(hostIdentity, pairing, (stream, _, ct) => host.RunSessionAsync(stream, ct));
        await listener.StartAsync(0, timeout.Token, loopbackOnly: true);
        port = listener.Port;
        host.Start();
        var offer = pairing.OpenPairingWindow(port);
        var viewer = new ViewerClient(viewerIdentity, pins, ffmpeg);
        await viewer.PairAsync("127.0.0.1", port, offer.Code, timeout.Token);
        Check(viewer.IsPaired("127.0.0.1", port) && new ViewerClient(viewerIdentity, pins, ffmpeg).IsPaired("127.0.0.1", port), "pin persists");
        Check(!viewer.ClipboardEnabled("127.0.0.1", port), "new pairing requires an explicit clipboard opt-in");
        viewer.SetClipboardEnabled("127.0.0.1", port, true);
        Check(new ViewerClient(viewerIdentity, pins, ffmpeg).ClipboardEnabled("127.0.0.1", port), "clipboard opt-in persists only with paired host state");
        viewer.SetClipboardEnabled("127.0.0.1", port, false);
        Check(!new ViewerClient(viewerIdentity, pins, ffmpeg).ClipboardEnabled("127.0.0.1", port), "clipboard opt-out survives reconnect");
        Check(viewer.SavedHosts.SequenceEqual(new[] { ("127.0.0.1", port) }), "saved host chooser contains paired address and port");
        var messages = Channel.CreateUnbounded<WireMessage>();
        var catalog = new TaskCompletionSource<RemoteCatalog>(TaskCreationOptions.RunContinuationsAsynchronously);
        var frame = new TaskCompletionSource<Size>(TaskCreationOptions.RunContinuationsAsynchronously);
        var locked = new TaskCompletionSource<RemoteCatalog>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumed = new TaskCompletionSource<Size>(TaskCreationOptions.RunContinuationsAsynchronously);
        var initialSettings = new TaskCompletionSource<RemoteHostSettings>(TaskCreationOptions.RunContinuationsAsynchronously);
        var changedSettings = new TaskCompletionSource<RemoteHostSettings>(TaskCreationOptions.RunContinuationsAsynchronously);
        var menus = new TaskCompletionSource<RemoteMenu>(TaskCreationOptions.RunContinuationsAsynchronously);
        var menuReply = new TaskCompletionSource<RemoteMenu>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pong = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receipt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var echoes = new System.Collections.Concurrent.ConcurrentQueue<string>();
        byte[] deniedReceipt = Enumerable.Repeat((byte)71, 16).ToArray();
        byte[] followingReceipt = Enumerable.Repeat((byte)72, 16).ToArray();
        byte[] ordinaryPing = Enumerable.Repeat((byte)73, 8).ToArray();
        byte[] followingPing = Enumerable.Repeat((byte)74, 8).ToArray();
        int unlocked = 0;
        int activeSource = (int)SourceKind.None;
        var displayed = Channel.CreateBounded<SourceKind>(new BoundedChannelOptions(4) { FullMode = BoundedChannelFullMode.DropOldest });
        using var viewerLifetime = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var viewing = viewer.ViewAsync("127.0.0.1", port, messages.Reader, list =>
        {
            Volatile.Write(ref activeSource, (int)(SourceChoice.Parse(list.Active)?.Kind ?? SourceKind.None));
            catalog.TrySetResult(list);
            if (list.Locked == true) locked.TrySetResult(list);
            else if (locked.Task.IsCompleted) Interlocked.Exchange(ref unlocked, 1);
        }, picture =>
        {
            using var ownedPicture = picture;
            Check(picture.Bgra is not null, "viewer receives raw SDR pixels");
            var size = new Size(picture.Bgra!.Value.Width, picture.Bgra.Value.Height);
            frame.TrySetResult(size);
            displayed.Writer.TryWrite((SourceKind)Volatile.Read(ref activeSource));
            if (Volatile.Read(ref unlocked) == 1) resumed.TrySetResult(size);
        }, viewerLifetime.Token, new ViewerCallbacks(Settings: settings =>
        {
            initialSettings.TrySetResult(settings);
            if (settings.Answering == 73) changedSettings.TrySetResult(settings);
        }, Menu: menu =>
        {
            if (menu.Answering == 0) menus.TrySetResult(menu);
            if (menu.Answering == 74) menuReply.TrySetResult(menu);
        }, Pong: milliseconds => pong.TrySetResult(milliseconds), PongPayload: payload =>
        {
            echoes.Enqueue(Convert.ToHexString(payload));
            if (payload.SequenceEqual(followingReceipt)) receipt.TrySetResult();
        }), new(960, 540, 30));
        try
        {
            var list = await AwaitWhileConnected(catalog.Task, viewing, timeout.Token);
            Check(list.MacName == "Test host" && list.Windows.Single().Id == 1, "synthetic source is the only catalog item");
            Check((await AwaitWhileConnected(initialSettings.Task, viewing, timeout.Token)).Settings.MaxFPS == 60, "host settings arrive after session admission");
            Check((await AwaitWhileConnected(menus.Task, viewing, timeout.Token)).Menus is not null, "viewer subscribes to host menus");
            Check(messages.Writer.TryWrite(ViewerCommands.ChangeSettings(new { token = 73, bitrate = 4_000_000 })), "send settings change");
            Check((await AwaitWhileConnected(changedSettings.Task, viewing, timeout.Token)).Settings.Bitrate == 4_000_000, "host acknowledges applied settings token");
            Check(messages.Writer.TryWrite(ViewerCommands.PressMenu(74, 999, "1.0", "Sample")), "send stale menu command");
            Check((await AwaitWhileConnected(menuReply.Task, viewing, timeout.Token)).Pressed == false, "host refuses a stale menu command");
            Check(messages.Writer.TryWrite(ViewerCommands.Clipboard("Sample text")) &&
                messages.Writer.TryWrite(new(MessageKind.Ping, 0, false, ordinaryPing)) &&
                messages.Writer.TryWrite(new(MessageKind.Ping, 0, false, deniedReceipt)) &&
                messages.Writer.TryWrite(new(MessageKind.Ping, 0, false, followingPing)) &&
                messages.Writer.TryWrite(new(MessageKind.Ping, 0, false, followingReceipt)), "send denied clipboard receipt sequence");
            await receipt.Task.WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
            Check(!echoes.Contains(Convert.ToHexString(deniedReceipt)) && echoes.Contains(Convert.ToHexString(ordinaryPing)) &&
                echoes.Contains(Convert.ToHexString(followingPing)), "denied clipboard suppresses only its receipt while ordinary and later receipt pings echo");
            Check(messages.Writer.TryWrite(ViewerCommands.SelectSource(new(SourceKind.Window, 1))), "send source change");
            var size = await AwaitWhileConnected(frame.Task, viewing, timeout.Token);
            Check(size == new Size(640, 360), "decoded synthetic image size");
            // Both sources use the same format. Every switch must accept a fresh
            // keyframe even when the HEVC parameter sets are byte-for-byte identical.
            foreach (var next in new[] { SourceKind.Desktop, SourceKind.Window, SourceKind.Desktop, SourceKind.Window })
            {
                while (displayed.Reader.TryRead(out _)) { }
                var clock = System.Diagnostics.Stopwatch.StartNew();
                Check(messages.Writer.TryWrite(ViewerCommands.SelectSource(next == SourceKind.Window ? new(next, 1) : new(next))),
                    "send repeated source change");
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(6));
                while (await displayed.Reader.ReadAsync(deadline.Token) != next) { }
                Console.WriteLine($"Loopback switch to {next}, first decoded frame in {clock.ElapsedMilliseconds} ms.");
            }
            Check(messages.Writer.TryWrite(ViewerCommands.Keyframe()), "send keyframe recovery request");
            using (var traffic = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token))
            {
                var sending = KeepSendingAsync(messages.Writer, traffic.Token);
                try
                {
                    Check(await AwaitWhileConnected(pong.Task, viewing, timeout.Token).WaitAsync(TimeSpan.FromSeconds(5)) >= 0,
                        "automatic ping continues during outbound traffic");
                }
                finally
                {
                    await traffic.CancelAsync();
                    try { await sending; } catch (OperationCanceledException) { }
                }
            }
            host.SetPairingVisible(true);
            var privateCatalog = await AwaitWhileConnected(locked.Task, viewing, timeout.Token);
            Check(privateCatalog.Windows.Length == 0 && SourceChoice.Parse(privateCatalog.Active)?.Kind == SourceKind.None,
                "pairing hides the active source and the catalog");
            host.SetPairingVisible(false);
            Check(await AwaitWhileConnected(resumed.Task, viewing, timeout.Token) == size, "video resumes after privacy pause");
            pairing.RemovePairedDevice(pairing.PairedDevices.Single().Fingerprint);
            try { await viewing.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception error) when (error is IOException or ObjectDisposedException) { }
            Check(viewing.IsCompleted && !viewerLifetime.IsCancellationRequested, "revocation disconnects viewer");
        }
        finally
        {
            await viewerLifetime.CancelAsync();
            try { await viewing; }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
        viewer.Forget("127.0.0.1", port);
        Check(!new ViewerClient(viewerIdentity, pins, ffmpeg).IsPaired("127.0.0.1", port) && viewer.SavedHosts.Length == 0, "forget removes pin from storage and host chooser");
    }

    private static async Task<T> AwaitWhileConnected<T>(Task<T> expected, Task connection, CancellationToken ct)
    {
        if (await Task.WhenAny(expected, connection).WaitAsync(ct) == connection)
        {
            await connection;
            throw new IOException("The test viewer disconnected before receiving its expected message.");
        }
        return await expected;
    }

    private static async Task KeepSendingAsync(ChannelWriter<WireMessage> messages, CancellationToken ct)
    {
        using var interval = new PeriodicTimer(TimeSpan.FromMilliseconds(40));
        while (await interval.WaitForNextTickAsync(ct))
            await messages.WriteAsync(new(MessageKind.ClientStats, 0, false, "{}"u8.ToArray()), ct);
    }
}
