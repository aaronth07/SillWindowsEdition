using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Sill.Windows.Networking;
using Sill.Windows.Files;
using Sill.Windows.Protocol;
using Sill.Windows.Viewer;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class MacCompatibilityTests
{
    internal static async Task RunAsync()
    {
        Matrix();
        var directory = Directory.CreateTempSubdirectory("sill-mac-compatibility-");
        try
        {
            await StorageAsync(directory.FullName);
            await FileDragRevocationAsync(directory.FullName);
            await AuthenticatedSessionAsync(directory.FullName);
        }
        finally { directory.Delete(true); }
        Console.WriteLine("PASS per-peer Mac feature detection, override persistence, live changes and authenticated downgrade");
    }

    private static RemoteCatalog Catalog(string[]? features = null) => new("Fixture", [], null, null,
        Wire.Decode<JsonElement>("{\"none\":{}}"u8), SillMacFeatures: features);

    private static void Matrix()
    {
        var pin = new SavedHost("example.test", 1, new byte[32]);
        var stock = Catalog();
        Check(MacCompatibility.Evaluate(pin, null, true).Status.Contains("Connect to this computer"),
            "unknown saved host requests a connection before reporting feature availability");
        var off = MacCompatibility.Evaluate(pin, stock, true);
        Check(!off.TitlebarHitTest && !off.FocusedWindow && !off.FinderDrag && !off.Hlg, "stock host has no branch capabilities");
        Check(off.CanOfferHlg && MacCompatibility.Evaluate(pin, null, true).CanOfferHlg &&
            !MacCompatibility.Evaluate(pin, stock, true, true, true, true).ReconnectRequired,
            "HDR Test accepts an initial offer without advertising branch features");
        Check(!MacCompatibility.Evaluate(pin, stock, false).CanOfferHlg &&
            !MacCompatibility.Evaluate(pin with { MacCompatibilityOverride = false }, stock, true).CanOfferHlg,
            "automatic detection off and per-host off suppress HDR offers");
        foreach (string[] advertised in new string[][] { [], ["focusedWindow"] })
            Check(MacCompatibility.Evaluate(pin with { SillMacFeatures = advertised }, null, true) is
                { CanOfferHlg: true, Hlg: false }, "a stale capability list cannot prevent an initial offer to an upgraded host");
        var marked = Catalog(["titlebarHitTest", "focusedWindow", "finderDrag", "hlg"]);
        var detected = MacCompatibility.Evaluate(pin, marked, true);
        Check(detected is { TitlebarHitTest: true, FocusedWindow: true, FinderDrag: true, Hlg: true }, "complete advertised Mac feature set");
        Check(!MacCompatibility.Evaluate(pin, marked, false).Hlg, "global automatic detection switch disables automatic Mac features");
        Check(!MacCompatibility.Evaluate(pin with { MacCompatibilityOverride = false }, marked, true).Hlg, "saved off overrides automatic detection");
        Check(MacCompatibility.Evaluate(pin with { MacCompatibilityOverride = true }, stock, false).Hlg, "manual legacy override enables unmarked Mac host");
        var subset = MacCompatibility.Evaluate(pin with { MacCompatibilityOverride = true },
            Catalog(["titlebarHitTest"]) with { FilesDrag = 1, FocusedWindowID = 7 }, false);
        Check(subset is { TitlebarHitTest: true, FocusedWindow: false, FinderDrag: false, Hlg: false }, "manual on honors a marked host feature subset");
        Check(!MacCompatibility.Evaluate(pin with { MacCompatibilityOverride = true }, Catalog([]), true).Hlg,
            "explicit empty marker differs from unmarked legacy host");
        var legacy = MacCompatibility.Evaluate(pin, stock with { FilesDrag = 1, FocusedWindowID = 7 }, true);
        Check(legacy is { TitlebarHitTest: true, FocusedWindow: true, FinderDrag: true, Hlg: false }, "older positive branch fields identify their associated features only");
        var locked = MacCompatibility.Evaluate(pin, marked with { Locked = true }, true);
        Check(locked is { TitlebarHitTest: false, FocusedWindow: false, FinderDrag: false }, "lock state suppresses interactive branch fields");
        Check(MacCompatibility.Project(marked with { FocusedWindowID = 7, Files = 2, FilesDrag = 1 }, off) is
            { FocusedWindowID: null, FilesDrag: null, Files: 2 }, "projection retains ordinary file transfer capability");
        Check(MacCompatibility.Evaluate(pin with { MacCompatibilityOverride = false }, stock with { HostPlatform = "windows" }, false) is
            { IsWindowsHost: true, UiEnabled: false, FocusedWindow: true, Hlg: true }, "Windows host extensions bypass Mac compatibility preference");
        Check(MacCompatibility.Evaluate(pin, stock with { VideoCapabilities = new(Codecs: ["hevc"]) }, true) is
            { IsWindowsHost: false, FocusedWindow: false, TitlebarHitTest: false }, "unmarked HEVC hosts retain standard display cycling");
        Check(!MacCompatibility.Evaluate(pin, stock with { HostPlatform = "macos", VideoCapabilities = new(Codecs: ["hevc"]) }, true).IsWindowsHost,
            "explicit Mac platform cannot be misclassified by a video capability");
        Check(MacCompatibility.Evaluate(pin, marked with { VideoCapabilities = new(Codecs: ["hevc"]) }, true) is
            { IsWindowsHost: false, UiEnabled: true, Hlg: true }, "Mac feature marker takes precedence over legacy Windows codec detection");
        Check(MacCompatibility.Evaluate(pin, Catalog([]), true).Status == "This host uses standard Sill controls." &&
            MacCompatibility.Evaluate(pin, Catalog(["futureFeature"]), true).Status == "This host uses standard Sill controls.",
            "empty or unknown feature markers do not claim supported features");
        Check(MacCompatibility.Evaluate(pin with { HostPlatform = "windows" }, null, false) is
            { IsWindowsHost: true, UiEnabled: false }, "saved Windows pairing identifies the host before a session");
        Check(!MacCompatibility.Evaluate(pin, marked, true, false, true, false).ReconnectRequired &&
            MacCompatibility.Evaluate(pin, marked, true, false, true, true).ReconnectRequired,
            "HDR reconnect requires a locally eligible display and decoder");
        var viewport = ViewerCommands.Viewport(new(800, 600, LocalCursor: true, TitlebarHitTest: true));
        var filtered = Wire.Decode<JsonElement>(MacCompatibility.FilterCommand(viewport, off)!.Payload);
        Check(filtered.GetProperty("localCursor").GetBoolean() && !filtered.TryGetProperty("titlebarHitTest", out _), "wire gate preserves stock local cursor support");
        var drag = new WireMessage(MessageKind.FileTransfer, 0, false, "{\"op\":\"pick\",\"dragFrom\":{\"windowID\":7}}"u8.ToArray());
        Check(MacCompatibility.FilterCommand(drag, off) is null, "queued Finder pull cannot bypass changed compatibility");
        var generic = new WireMessage(MessageKind.FileTransfer, 0, false, "{\"op\":\"offer\",\"dropWindowID\":7,\"future\":true}"u8.ToArray());
        var genericJson = Wire.Decode<JsonElement>(MacCompatibility.FilterCommand(generic, off)!.Payload);
        Check(genericJson.GetProperty("future").GetBoolean() && !genericJson.TryGetProperty("dropWindowID", out _), "ordinary file commands preserve extension fields");
        Check(Wire.Decode<RemoteCatalog>("{\"macName\":\"Fixture\",\"windows\":[],\"active\":{\"none\":{}},\"sillMacFeatures\":[null]}"u8) is { IsValid: false },
            "invalid feature advertisement is rejected");
    }

    private static async Task StorageAsync(string directory)
    {
        using var identity = HostIdentity.CreateEphemeral();
        string path = Path.Combine(directory, "saved.dpapi");
        byte[] fingerprint = Enumerable.Repeat((byte)1, 32).ToArray();
        SecretFile.Write(path, Wire.Encode(new[]
        {
            new SavedHost("one.example", 1234, fingerprint, SillMacFeatures: []),
            new SavedHost("alias.example", 1234, fingerprint),
            new SavedHost("other.example", 1234, Enumerable.Repeat((byte)2, 32).ToArray())
        }));
        var client = new ViewerClient(identity, path, "unused");
        client.SetMacCompatibility("one.example", 1234, true);
        Check(client.CompatibilityFor("alias.example", 1234, false).Override == true &&
            client.CompatibilityFor("other.example", 1234, true).Override is null, "override belongs to the paired fingerprint across address aliases");
        var restored = new ViewerClient(identity, path, "unused");
        Check(restored.CompatibilityFor("one.example", 1234, false) is { Override: true, Hlg: false }, "empty feature marker survives DPAPI roundtrip");
        await Task.WhenAll(Task.Run(() => { for (int i = 0; i < 12; i++) client.SetMacCompatibility("one.example", 1234, i % 2 == 0); }),
            Task.Run(() => { for (int i = 0; i < 12; i++) client.SetClipboardEnabled("one.example", 1234, true, true); }));
        restored = new ViewerClient(identity, path, "unused");
        Check(restored.ClipboardEnabled("one.example", 1234) && restored.ClipboardImagesEnabled("one.example", 1234) &&
            restored.CompatibilityFor("alias.example", 1234, true).Override == false, "concurrent DPAPI settings writes retain clipboard and compatibility changes");
        client.SetMacCompatibility("one.example", 1234, null);
        Check(new ViewerClient(identity, path, "unused").CompatibilityFor("alias.example", 1234, true).Override is null,
            "automatic mode persists as a nullable override");
        client.Forget("one.example", 1234);
        Check(!client.CompatibilityFor("one.example", 1234, true).UiEnabled && client.IsPaired("alias.example", 1234), "forget removes only the selected saved address");
    }

    private static async Task FileDragRevocationAsync(string directory)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var messages = Channel.CreateUnbounded<WireMessage>();
        await using var files = new ViewerFileSession(Path.Combine(directory, "drag"), messages.Writer.WriteAsync,
            (_, _) => Task.FromResult(false), _ => { }, timeout.Token);
        var catalog = Catalog() with { Active = Wire.Decode<JsonElement>("{\"window\":{\"_0\":7}}"u8), Files = 2, FilesDrag = 1 };
        await files.UpdatePairingAsync(true);
        await files.UpdateCatalogAsync(catalog);
        var picking = files.GetFilesAsync(new TransferDragPoint(7, .25, .75), timeout.Token);
        var queued = await messages.Reader.ReadAsync(timeout.Token);
        long generation = files.Generation;
        Check(FileTransferCodec.DecodeControl(queued.Payload)?.DragFrom is not null, "Finder pick starts with the advertised drag capability");
        await files.UpdateCatalogAsync(catalog with { FilesDrag = null });
        try { await picking; throw new InvalidOperationException("Revoked Finder pick completed successfully."); }
        catch (OperationCanceledException) { }
        Check(files.Generation > generation && queued.CanSend?.Invoke() == false && files.Allowed(2),
            "revoked Finder capability cancels queued drag while ordinary file sharing remains available");
    }

    private static async Task AuthenticatedSessionAsync(string directory)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var hostIdentity = HostIdentity.CreateEphemeral();
        using var viewerIdentity = HostIdentity.CreateEphemeral();
        using var pairing = new PairingManager(hostIdentity, null, "Compatibility fixture");
        var changes = Channel.CreateUnbounded<RemoteCatalog>();
        var catalogs = Channel.CreateUnbounded<RemoteCatalog>();
        var outgoing = Channel.CreateUnbounded<WireMessage>();
        var pointer = new TaskCompletionSource<RemotePointer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedViewport = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LanServer(hostIdentity, pairing, async (stream, _, token) =>
        {
            Check((await Wire.ReadAsync(stream, Wire.MaxClientPayload, token))?.Kind == MessageKind.Hello, "authenticated viewer sends Hello");
            var initial = Catalog(["titlebarHitTest"]) with { FocusedWindowID = 7, Files = 2, FilesDrag = 1 };
            await Wire.WriteAsync(stream, MessageKind.WindowList, Wire.Encode(initial), token);
            var writes = Task.Run(async () =>
            {
                await foreach (var catalog in changes.Reader.ReadAllAsync(token))
                {
                    await Wire.WriteAsync(stream, MessageKind.WindowList, Wire.Encode(catalog), token);
                    await Wire.WriteAsync(stream, MessageKind.MacPointer, Wire.Encode(new RemotePointer(.2, .3, true, WindowID: 7, TitlebarHit: "title")), token);
                }
            }, token);
            try
            {
                while (await Wire.ReadAsync(stream, Wire.MaxClientPayload, token) is { } message)
                    if (message.Kind == MessageKind.Viewport) observedViewport.TrySetResult(Wire.Decode<JsonElement>(message.Payload));
            }
            finally { changes.Writer.TryComplete(); try { await writes; } catch (OperationCanceledException) { } }
        });
        await server.StartAsync(0, timeout.Token, loopbackOnly: true);
        string path = Path.Combine(directory, "session.dpapi");
        var client = new ViewerClient(viewerIdentity, path, "unused");
        await client.PairAsync("127.0.0.1", server.Port, pairing.OpenPairingWindow(server.Port).Code, timeout.Token);
        Check(client.CompatibilityFor("127.0.0.1", server.Port, false).IsWindowsHost, "verified Windows pairing result carries host platform");
        bool autoDetect = false;
        using var session = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var viewing = client.ViewAsync("127.0.0.1", server.Port, outgoing.Reader, list => catalogs.Writer.TryWrite(list),
            frame => frame.Dispose(), session.Token, callbacks: new(Pointer: value => pointer.TrySetResult(value)),
            autoDetectMacFeatures: () => Volatile.Read(ref autoDetect));
        try
        {
            var initial = await catalogs.Reader.ReadAsync(timeout.Token);
            Check(initial is { FocusedWindowID: null, FilesDrag: null, Files: 2, EffectiveMacFeatures.TitlebarHitTest: false },
                "fresh authenticated Mac catalog replaces Windows pairing metadata and obeys global setting");
            Volatile.Write(ref autoDetect, true);
            client.RefreshMacCompatibility("127.0.0.1", server.Port);
            Check((await catalogs.Reader.ReadAsync(timeout.Token)).EffectiveMacFeatures is { TitlebarHitTest: true, Hlg: false },
                "global setting immediately reprojects cached raw catalog");
            client.SetMacCompatibility("127.0.0.1", server.Port, false);
            await catalogs.Reader.ReadAsync(timeout.Token);
            await outgoing.Writer.WriteAsync(ViewerCommands.Viewport(new(800, 600, LocalCursor: true, TitlebarHitTest: true)), timeout.Token);
            var sent = await observedViewport.Task.WaitAsync(timeout.Token);
            Check(!sent.TryGetProperty("titlebarHitTest", out _) && sent.GetProperty("localCursor").GetBoolean(), "actual TLS writer gates queued viewport extensions");
            client.SetMacCompatibility("127.0.0.1", server.Port, null);
            await catalogs.Reader.ReadAsync(timeout.Token);
            await changes.Writer.WriteAsync(Catalog(["titlebarHitTest"]), timeout.Token);
            await catalogs.Reader.ReadAsync(timeout.Token);
            Check((await pointer.Task.WaitAsync(timeout.Token)) is { WindowID: 7, TitlebarHit: "title" }, "titlebar-only marker retains pointer correlation ID");
            await changes.Writer.WriteAsync(Catalog(), timeout.Token);
            Check((await catalogs.Reader.ReadAsync(timeout.Token)).EffectiveMacFeatures is { TitlebarHitTest: false, Hlg: false }, "stock downgrade clears fresh capability state");
            Check(new ViewerClient(viewerIdentity, path, "unused").CompatibilityFor("127.0.0.1", server.Port, true) is
                { IsWindowsHost: false, TitlebarHitTest: false, Hlg: false }, "downgraded capability cache stays cleared after restart");
            Check(ReferenceEquals(client.CompatibilityFor("127.0.0.1", server.Port, true), client.CompatibilityFor("127.0.0.1", server.Port, true)),
                "unchanged compatibility lookups reuse immutable state");
            File.Delete(path);
            Directory.CreateDirectory(path);
            await changes.Writer.WriteAsync(Catalog(["hlg"]), timeout.Token);
            Check((await catalogs.Reader.ReadAsync(timeout.Token)).EffectiveMacFeatures is { Hlg: true } && !viewing.IsCompleted,
                "optional capability cache write failure preserves the authenticated live stream");
        }
        finally
        {
            await session.CancelAsync();
            try { await viewing; } catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException) { }
        }
    }
}
