using Sill.Windows.Host;
using Sill.Windows.Desktop;
using Sill.Windows.Files;
using Sill.Windows.Protocol;
using System.Drawing;
using System.Net;
using System.Net.Sockets;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class HostResizeTests
{
    internal static async Task RunAsync()
    {
        CheckDesktopApps();
        await OwnedDisplayModeTests.RunAsync();
        await BeforeSelectionAsync(false);
        await BeforeSelectionAsync(true);
        var alternative = new Backend { ActivatedMode = new(1920, 1080, 59) };
        await using (var actual = new VirtualDesktop(() => alternative))
        {
            actual.SetDesired(new(2560, 1440));
            await Until(() => actual.DisplayName == "fixture");
            await Task.Delay(650);
            Check(actual.DisplayMode == alternative.ActivatedMode && alternative.Adds == 1 &&
                alternative.Probes == 0 && alternative.Removes == 0, "use the active Windows mode without recreating it");
        }
        await ViewerHandoffAsync(false);
        await ViewerHandoffAsync(true);
        await ClosingWindowAsync();
        await RevokedSessionAsync();
        var backend = new Backend();
        await using (var desktop = new VirtualDesktop(() => backend))
        {
            desktop.SetDesired(new(1280, 720));
            await Until(() => desktop.DisplayName == "fixture");
            desktop.SetDesired(new(1600, 900));
            Check(desktop.DisplayName is null && desktop.OwnedDisplayName == "fixture",
                "a resized virtual output stops being shareable immediately while ownership remains available for cleanup");
            desktop.SetDesired(new(1280, 720));
            Check(desktop.DisplayName == "fixture",
                "returning to the active mode during resize debounce resumes the existing output");
            desktop.SetDesired(null);
            Check(desktop.DisplayName is null,
                "disabling a virtual output immediately prevents capture before asynchronous removal");
            await Until(() => backend.Removes == 1);
        }

        var delayed = new Backend { Activation = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using (var desktop = new VirtualDesktop(() => delayed))
        {
            desktop.SetDesired(new(1280, 720));
            await Until(() => delayed.Adds == 1);
            desktop.SetDesired(new(1600, 900));
            delayed.Activation.SetResult();
            await Until(() => desktop.OwnedDisplayName == "fixture");
            Check(desktop.DisplayName is null, "superseded activation remains hidden from capture");
            desktop.SetDesired(new(1280, 720));
            Check(desktop.DisplayName == "fixture" && delayed.Adds == 1 && delayed.Removes == 0,
                "returning to a superseded activation's mode resumes capture without another topology change");
        }
        Check(delayed.Removes == 1, "shutdown removes the resumed session output exactly once");

        var headless = new Backend();
        await using (var desktop = new VirtualDesktop(() => headless, canReplace: _ => false))
        {
            desktop.SetDesired(new(1280, 720));
            await Until(() => desktop.DisplayMode == new VirtualDisplayMode(1280, 720));
            desktop.SetDesired(new(1600, 900));
            await Until(() => desktop.Error != null);
            Check(desktop.DisplayName == "fixture" && desktop.DisplayMode == new VirtualDisplayMode(1280, 720) &&
                headless.Adds == 1 && headless.Removes == 0, "unsupported mode keeps the only active display and reports its actual resolution");
            await Task.Delay(230);
            Check(headless.Probes == 1, "an unsupported headless mode is probed once");
        }
        var slowDisplay = new Backend();
        await using (var desktop = new VirtualDesktop(() => slowDisplay))
        {
            desktop.SetDesired(new(1280, 720));
            await Until(() => desktop.DisplayMode is { Fps: 60 });
            desktop.SetDesired(new(1280, 720, 120));
            await Until(() => desktop.Error is not null);
            Check(desktop.DisplayMode is { Fps: 60 } && slowDisplay.Removes == 0,
                "an unsupported higher refresh rate keeps the current output and its actual refresh rate");
        }
        var busy = new Backend();
        bool allowRestore = false;
        await using (var desktop = new VirtualDesktop(() => busy, () => Volatile.Read(ref allowRestore)))
        {
            desktop.SetDesired(new(1280, 720));
            await Until(() => desktop.DisplayMode is { Width: 1280 });
            desktop.SetDesired(new(1600, 900));
            await Until(() => desktop.Error != null);
            desktop.SetDesired(new(1280, 720));
            Check(desktop.DisplayName == "fixture" && desktop.Error is null && busy.Removes == 0,
                "returning to the existing mode recovers a display retained for a busy window");
            Volatile.Write(ref allowRestore, true);
        }
        var superseded = new Backend();
        VirtualDesktop? pendingDesktop = null;
        await using (var desktop = new VirtualDesktop(() => superseded, () =>
        {
            pendingDesktop!.SetDesired(new(1280, 720));
            return true;
        }, beforeShutdown: () => true))
        {
            pendingDesktop = desktop;
            desktop.SetDesired(new(1280, 720));
            await Until(() => desktop.DisplayName != null);
            desktop.SetDesired(new(1600, 900));
            await Until(() => superseded.Probes == 1 && desktop.DisplayMode == new VirtualDisplayMode(1280, 720));
            Check(superseded.Removes == 0, "a resize withdrawn during window restoration preserves the output");
        }
        var uncertain = new Backend { FailConfirmation = true };
        await using (var desktop = new VirtualDesktop(() => uncertain))
        {
            desktop.SetDesired(new(1280, 720));
            await Until(() => desktop.DisplayName != null);
            desktop.SetDesired(new(1600, 900));
            await Until(() => desktop.Error != null && uncertain.Removes == 1);
            await Task.Delay(230);
            Check(desktop.DisplayName is null && uncertain.Probes == 1 && uncertain.Adds == 1 && uncertain.Removes == 1,
                "an unconfirmed mode is removed without another automatic attachment");
            desktop.SetDesired(null);
            desktop.SetDesired(new(1280, 720));
            Check(desktop.DisplayName is null, "a quick off/on cannot publish an unconfirmed mode");
            await Until(() => desktop.DisplayMode == new VirtualDisplayMode(1280, 720));
            Check(uncertain.Removes == 1 && uncertain.Adds == 2, "an explicit retry replaces the uncertain output once");
        }

        var late = new Backend { Activation = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using (var desktop = new VirtualDesktop(() => late))
        {
            desktop.SetDesired(new(1280, 720));
            await Until(() => late.Adds == 1);
            var pending = Interlocked.Exchange(ref late.Activation, null)!;
            desktop.SetDesired(null);
            desktop.SetDesired(new(1600, 900));
            pending.SetException(new IOException("Generated failure after a new session request."));
            await Until(() => desktop.DisplayMode == new VirtualDisplayMode(1600, 900));
            Check(late.Removes == 1 && late.Adds == 2 && desktop.Error is null,
                "a late creation failure releases its output and preserves the newer retry");
        }

        var removal = new Backend { FailRemoval = true };
        await using (var desktop = new VirtualDesktop(() => removal))
        {
            desktop.SetDesired(new(1280, 720));
            await Until(() => desktop.DisplayName != null);
            desktop.SetDesired(new(1600, 900));
            await Until(() => desktop.Error != null);
            desktop.SetDesired(new(1280, 720));
            Check(desktop.DisplayName is null, "an output awaiting removal confirmation stays hidden");
            Volatile.Write(ref removal.FailRemoval, false);
            await Until(() => desktop.DisplayMode == new VirtualDisplayMode(1280, 720));
            Check(removal.Removes == 1 && removal.Adds == 2, "a failed removal recovers even when the requested size returns to the original");
        }
    }

    private static async Task BeforeSelectionAsync(bool failActivation)
    {
        var output = new Backend();
        if (failActivation) output.Activation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = new StreamHost("Test host", "unused", true, () => [], audioCapability: false,
            displayFixture: () => output);
        host.ChangeSettings(new(null, null, null, null, null, VirtualDesktop: true));
        host.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var viewer = new TcpClient();
        await viewer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, deadline.Token);
        using var server = await listener.AcceptTcpClientAsync(deadline.Token);
        var session = host.RunSessionAsync(server.GetStream(), deadline.Token);
        try
        {
            Check(output.Adds == 0, "an idle host creates no output");
            await Wire.WriteAsync(viewer.GetStream(), MessageKind.Hello, Wire.Encode(new { protocol = 1 }), deadline.Token);
            if (failActivation)
            {
                var stream = viewer.GetStream();
                await Wire.WriteAsync(stream, MessageKind.SelectSource, Wire.Encode(new SourceChoice(SourceKind.Desktop).ToWire()), deadline.Token);
                await Wire.WriteAsync(stream, MessageKind.NextDisplay, ReadOnlyMemory<byte>.Empty, deadline.Token);
                await Until(() => output.Adds == 1);
                output.Activation!.SetException(new IOException("Simulated activation failure."));
                await Until(() => output.Removes == 1 && host.State.VirtualDesktopNote?.Contains("Simulated activation failure") == true);
                while (true)
                {
                    var packet = await Wire.ReadAsync(stream, Wire.MaxOtherHostPayload, deadline.Token) ?? throw new EndOfStreamException();
                    if (packet.Kind != MessageKind.WindowList) continue;
                    var catalog = Wire.Decode<System.Text.Json.JsonElement>(packet.Payload);
                    if (catalog.TryGetProperty("desktopVirtual", out _)) continue;
                    Check(SourceChoice.Parse(catalog.GetProperty("active"))?.Kind == SourceKind.None &&
                        output.Adds == 1, "failed virtual output disappears without switching to physical desktop or retrying");
                    return;
                }
            }
            // Some clients wait for the desktop catalog before sending a viewport.
            await Until(() => output.Mode is not null);
            host.SetSharingPaused(true);
            await Task.Delay(700, deadline.Token);
            host.SetSharingPaused(false);
            await Wire.WriteAsync(viewer.GetStream(), MessageKind.Viewport, Wire.Encode(new Viewport(800, 1200, 1, 60)), deadline.Token);
            await Until(() => host.LatestViewport?.Height == 1200);
            await Task.Delay(600, deadline.Token);
            Check(output.Adds == 1 && output.Removes == 0 && output.Probes == 0,
                "pause and late viewport preserve the output created before selection");
            viewer.Dispose();
            await Until(() => host.Status.Devices == 0 && output.Mode is null && output.Removes == 1);
            Check(host.State.Settings.VirtualDesktop && host.State.VirtualDesktopNote?.Contains("last viewer leaves") == true,
                "idle hosting removes the output without disabling the virtual desktop for future viewers");
            using var reconnect = new TcpClient();
            await reconnect.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, deadline.Token);
            using var secondServer = await listener.AcceptTcpClientAsync(deadline.Token);
            var secondSession = host.RunSessionAsync(secondServer.GetStream(), deadline.Token);
            await Wire.WriteAsync(reconnect.GetStream(), MessageKind.Hello, Wire.Encode(new { protocol = 1 }), deadline.Token);
            await Wire.WriteAsync(reconnect.GetStream(), MessageKind.Viewport, Wire.Encode(new Viewport(393, 852, 1, 120)), deadline.Token);
            await Until(() => host.LatestViewport?.Width == 393 && output.Mode is not null);
            await Task.Delay(500, deadline.Token);
            Check(output.Adds == 2 && output.Removes == 1 && output.Probes == 0 && output.Mode is { Width: 640, Fps: 60 },
                "a new session attaches once using the new viewer's dimensions");
            reconnect.Dispose();
            await Until(() => host.Status.Devices == 0 && output.Removes == 2 && output.Mode is null);
            await Task.Delay(450, deadline.Token);
            Check(output.Adds == 2 && output.Removes == 2, "idle maintenance never reattaches a removed display");
            try { await secondSession; } catch (Exception e) when (e is OperationCanceledException or IOException) { }
        }
        finally
        {
            await deadline.CancelAsync();
            try { await session; }
            catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException) { }
        }
    }

    private static void CheckDesktopApps()
    {
        var change = Wire.Decode<SettingsChange>("{\"virtualDesktopApps\":false}"u8.ToArray())!;
        var saved = new HostPreferences(new StreamSettings().Apply(change)).Validated();
        Check(new StreamSettings().VirtualDesktopApps && !saved.Settings.VirtualDesktopApps &&
            !saved.Settings.Apply(new(null, null, null, null, null)).VirtualDesktopApps,
            "virtual desktop app placement defaults on and preserves a disabled preference");
        var first = new Placement();
        var second = new Placement(2);
        var platforms = new Queue<Placement>([first, second]);
        var apps = new VirtualDesktopApps(() => new SharedWindowSize(platforms.Dequeue()));
        var area = new Rectangle(4096, 0, 1024, 768);
        Check(!apps.Place(first.Resolve(1)! with { Minimized = true }, area) && first.Bounds == Placement.Original,
            "minimized windows wait for restoration");
        Check(apps.Place(first.Resolve(1)!, area) && apps.Place(second.Resolve(2)!, area) &&
            area.Contains(first.Bounds) && area.Contains(second.Bounds), "each app has a separate placement");
        var manual = new Rectangle(4100, 30, 500, 400);
        second.Place(2, manual, true);
        first.Minimized = true;
        Check(apps.Restore() && first.Bounds == Placement.Original && second.Bounds == manual,
            "restore a minimized app and preserve a local move of another app");
    }

    internal static async Task VirtualDesktopVideoAsync(string ffmpeg)
    {
        var output = new Backend();
        var placement = new Placement();
        await using var host = new StreamHost("Test host", ffmpeg, true, () => [], audioCapability: false,
            windowFixture: placement, displayFixture: () => output);
        host.ChangeSettings(new(null, 120, null, 2, null, VirtualDesktop: true, VirtualDisplay: true));
        host.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(22));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var viewer = new TcpClient();
        var ct = deadline.Token;
        await viewer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, ct);
        using var server = await listener.AcceptTcpClientAsync(ct);
        var session = host.RunSessionAsync(server.GetStream(), ct);
        try
        {
            var stream = viewer.GetStream();
            await Wire.WriteAsync(stream, MessageKind.Hello, Wire.Encode(new { protocol = 1 }), ct);
            await Wire.WriteAsync(stream, MessageKind.Viewport, Wire.Encode(new Viewport(1024, 1366, 1, 30)), ct);
            await Wire.WriteAsync(stream, MessageKind.SelectSource, Wire.Encode(new SourceChoice(SourceKind.Desktop).ToWire()), ct);
            // Stock iOS cycles displays with a zero-length kind 47 payload, including while the output starts.
            await Wire.WriteAsync(stream, MessageKind.NextDisplay, ReadOnlyMemory<byte>.Empty, ct);
            await Until(() => output.Mode != null);
            Check(output.Mode == new VirtualDisplayMode(1024, 1366), "portrait tablet uses points even with a 2x capture limit");
            bool shown = false, parameters = false, key = false;
            int frames = 0;
            while (frames < 3)
            {
                var packet = await Wire.ReadAsync(stream, Wire.MaxFramePayload, ct) ?? throw new EndOfStreamException();
                if (packet.Kind == MessageKind.HostSettings)
                {
                    var json = Wire.Decode<System.Text.Json.JsonElement>(packet.Payload);
                    shown = json.GetProperty("virtualDesktopState").GetProperty("shown").GetBoolean();
                    Check(json.GetProperty("settings").GetProperty("virtualDesktopApps").GetBoolean(),
                        "the host advertises virtual desktop app placement");
                    if (shown) Check(json.GetProperty("stream").GetProperty("height").GetInt32() == 1366, "virtual desktop height matches the stream");
                }
                if (packet.Kind == MessageKind.ParameterSets) parameters = shown;
                if (packet.Kind == MessageKind.Frame && shown)
                {
                    if (packet.IsKeyframe && parameters) key = true;
                    if (key && packet.Payload.Length > 0) frames++;
                }
            }
            var launch = Wire.Encode(new AppRequest("test"));
            await Wire.WriteAsync(stream, MessageKind.LaunchApp, launch, ct);
            await Until(() => placement.Bounds.X == 4096);
            Check(placement.Bounds.Size == Placement.Original.Size, "launch keeps the desktop selected and the app at its original size");
            host.ChangeSettings(new(null, null, null, null, null, VirtualDesktopApps: false));
            await Until(() => placement.Bounds == Placement.Original);
            host.ChangeSettings(new(null, null, null, null, null, VirtualDesktopApps: true));
            await Wire.WriteAsync(stream, MessageKind.LaunchApp, launch, ct);
            await Until(() => placement.Bounds.X == 4096);
            viewer.Dispose();
            await Until(() => host.Status.Devices == 0 && placement.Bounds == Placement.Original && output.Removes == 1);
            Check(output.Adds == 1 && output.Probes == 0, "desktop playback needs only one display");
            Console.WriteLine("PASS iOS desktop cycle during activation, virtual HEVC keyframe and continued video.");
        }
        finally
        {
            await deadline.CancelAsync();
            try { await session; }
            catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException) { }
        }
    }

    private static async Task ViewerHandoffAsync(bool staged)
    {
        var placement = new Placement();
        var simulated = new Backend { SupportsModeChange = true };
        await using var host = new StreamHost("Test host", "unused", true, () => [], audioCapability: false, windowFixture: placement,
            displayFixture: staged ? () => simulated : null);
        host.SetFitSharedWindows(true);
        host.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(24));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var first = new TcpClient();
        await first.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, deadline.Token);
        using var firstServer = await listener.AcceptTcpClientAsync(deadline.Token);
        using var second = new TcpClient();
        await second.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, deadline.Token);
        using var secondServer = await listener.AcceptTcpClientAsync(deadline.Token);
        var one = host.RunSessionAsync(firstServer.GetStream(), deadline.Token);
        var two = host.RunSessionAsync(secondServer.GetStream(), deadline.Token);
        try
        {
            await Wire.WriteAsync(first.GetStream(), MessageKind.Hello, Wire.Encode(new { protocol = 1 }), deadline.Token);
            await Wire.WriteAsync(second.GetStream(), MessageKind.Hello, Wire.Encode(new { protocol = 1 }), deadline.Token);
            await Until(() => host.Status.Devices == 2);
            await Wire.WriteAsync(first.GetStream(), MessageKind.SelectSource, Wire.Encode(new SourceChoice(SourceKind.Window, 1).ToWire()), deadline.Token);
            await SendViewport(second.GetStream(), new(900, 700, null, 60));
            await SendViewport(first.GetStream(), new(800, 600, 1, 60));
            Check(placement.Bounds.Size == new Size(800, 600), "an idle host fits the shared app before replying to the following ping");
            await SendViewport(second.GetStream(), new(900, 700, null, 30));
            Check(host.LatestViewport is { Width: 800, Scale: 1 }, "a viewer sending only cursor or FPS changes cannot displace the sizing viewer");
            if (staged)
            {
                host.ChangeSettings(new(null, 120, null, null, null, VirtualDesktop: true, VirtualDisplay: true));
                await Until(() => placement.Bounds == new Rectangle(4096, 0, 800, 600));
                await SendViewport(first.GetStream(), new(1240, 720, 1, 60));
                await Until(() => placement.Bounds == new Rectangle(4096, 0, 1240, 720));
                await SendViewport(first.GetStream(), new(720, 920, 1, 60));
                await Until(() => placement.Bounds == new Rectangle(4096, 0, 720, 920));
                Check(simulated.Adds == 1 && simulated.Probes == 0 && simulated.Removes == 0,
                    "landscape and portrait app resizes inside the staging area never change the output mode");
                await SendViewport(first.GetStream(), new(2000, 1100, 1, 60));
                await Until(() => placement.Bounds == new Rectangle(4096, 0, 1280, 704));
                Check(simulated.Mode == new VirtualDisplayMode(1280, 960) && simulated.Probes == 0 && simulated.Adds == 1 &&
                    simulated.Removes == 0, "a larger app fits without a display mode change");
                await Wire.WriteAsync(first.GetStream(), MessageKind.SelectSource, Wire.Encode(new SourceChoice(SourceKind.Desktop).ToWire()), deadline.Token);
                await Wire.WriteAsync(first.GetStream(), MessageKind.NextDisplay, Wire.Encode(new { number = 2 }), deadline.Token);
                await SendViewport(first.GetStream(), new(1024, 768, null, 60));
                await Until(() => simulated.Mode == new VirtualDisplayMode(1280, 960) && placement.Bounds == Placement.Original);
                await SendViewport(second.GetStream(), new(1504, 900, null, 120));
                await Until(() => simulated.Mode == new VirtualDisplayMode(1280, 960));
                await Wire.WriteAsync(second.GetStream(), MessageKind.ChangeSettings, Wire.Encode(new { token = 81 }), deadline.Token);
                while (true)
                {
                    var reply = await Wire.ReadAsync(second.GetStream(), Wire.MaxClientPayload, deadline.Token) ?? throw new EndOfStreamException();
                    if (reply.Kind != MessageKind.HostSettings) continue;
                    using var json = System.Text.Json.JsonDocument.Parse(reply.Payload);
                    if (!json.RootElement.TryGetProperty("answering", out var answer) || answer.ValueKind != System.Text.Json.JsonValueKind.Number ||
                        answer.GetInt64() != 81) continue;
                    var state = json.RootElement.GetProperty("virtualDesktopState");
                    Check(state.GetProperty("size").GetString() == "1280x960@1" && state.GetProperty("hz").GetInt32() == 60,
                        "both viewers receive confirmed size and refresh of the shared output");
                    break;
                }
                host.ChangeSettings(new(null, null, null, null, null, VirtualDesktop: false));
                while (true)
                {
                    var packet = await Wire.ReadAsync(second.GetStream(), Wire.MaxOtherHostPayload, deadline.Token) ?? throw new EndOfStreamException();
                    if (packet.Kind != MessageKind.WindowList) continue;
                    var catalog = Wire.Decode<System.Text.Json.JsonElement>(packet.Payload);
                    if (catalog.TryGetProperty("desktopVirtual", out _)) continue;
                    Check(SourceChoice.Parse(catalog.GetProperty("active"))?.Kind == SourceKind.None &&
                        simulated.Removes == 0 && host.State.Settings.VirtualDisplay,
                        "disabling desktop sharing ends that share while retaining the app staging display");
                    break;
                }
                first.Dispose();
                await Until(() => host.Status.Devices == 1 && simulated.Mode == new VirtualDisplayMode(1280, 960));
                second.Dispose();
                await Until(() => host.Status.Devices == 0 && simulated.Mode is null);
                Check(simulated.Adds == 1 && simulated.Removes == 1 && simulated.Probes == 0,
                    "last disconnect removes the only output after source and viewer switches");
                return;
            }
            first.Dispose();
            await Until(() => host.Status.Devices == 1 && placement.Bounds == Placement.Original);
            Check(host.LatestViewport is { Scale: null }, "the remaining viewer's scale-off viewport restores the fitted physical window");
            await SendViewport(second.GetStream(), new(880, 640, 1, 60));
            await Until(() => placement.Bounds.Size == new Size(880, 640));
            Volatile.Write(ref placement.Minimized, true);
            second.Dispose();
            await Until(() => host.Status.Devices == 0 && placement.Bounds == Placement.Original);
            Check(Volatile.Read(ref placement.Minimized), "the last disconnect restores a minimized app's normal frame while the host keeps running");
            Check(StreamHost.DefaultVirtualViewport is { Width: 1920, Height: 1080 },
                "virtual staging and display creation share the same fallback dimensions");
        }
        finally
        {
            await deadline.CancelAsync();
            try { await Task.WhenAll(one, two); }
            catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException) { }
        }

        async Task SendViewport(Stream stream, Viewport viewport)
        {
            await Wire.WriteAsync(stream, MessageKind.Viewport, Wire.Encode(viewport), deadline.Token);
            byte[] nonce = Guid.NewGuid().ToByteArray();
            await Wire.WriteAsync(stream, MessageKind.Ping, nonce, deadline.Token);
            while (await Wire.ReadAsync(stream, Wire.MaxClientPayload, deadline.Token) is { } message)
                if (message.Kind == MessageKind.Pong && message.Payload.SequenceEqual(nonce)) return;
            throw new EndOfStreamException();
        }
    }

    private static async Task ClosingWindowAsync()
    {
        var placement = new Placement();
        await using var host = new StreamHost("Test host", "unused", true, () => [], audioCapability: false,
            windowFixture: placement, fileDestination: Path.GetTempPath());
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PickFiles = async token =>
        {
            started.SetResult(token);
            await Task.Delay(Timeout.Infinite, token);
            return [];
        };
        host.SetShareFiles(true);
        host.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var viewer = new TcpClient();
        await viewer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, ct);
        using var server = await listener.AcceptTcpClientAsync(ct);
        var session = host.RunSessionAsync(server.GetStream(), ct);
        try
        {
            var stream = viewer.GetStream();
            await Wire.WriteAsync(stream, MessageKind.Hello, Wire.Encode(new { protocol = 1, files = 1 }), ct);
            await Wire.WriteAsync(stream, MessageKind.SelectSource, Wire.Encode(new SourceChoice(SourceKind.Window, 1).ToWire()), ct);
            var pick = FileTransferCodec.Control(new("pick", Transfer: 1));
            await Wire.WriteAsync(stream, pick.Kind, pick.Payload, ct);
            var picker = await started.Task.WaitAsync(ct);
            Check(!picker.IsCancellationRequested, "picker belongs to the active window");
            Volatile.Write(ref placement.Closed, true);
            await Until(() => picker.IsCancellationRequested);
            Check(host.Status.Devices == 1, "closing the shared window cancels the picker without disconnecting the viewer");
        }
        finally
        {
            await deadline.CancelAsync();
            try { await session; }
            catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException) { }
        }
    }

    private static async Task RevokedSessionAsync()
    {
        using var cancellation = new CancellationTokenSource();
        var clipboard = new RevokingClipboard();
        var placement = new Placement();
        await using var host = new StreamHost("Host", "unused", true, () => [], audioCapability: false,
            clipboardFixture: clipboard, windowFixture: placement, fileDestination: Path.GetTempPath());
        host.SetFitSharedWindows(true);
        host.SetClipboard(true, 0);
        using var commands = new MemoryStream();
        await Wire.WriteAsync(commands, MessageKind.Hello, Wire.Encode(new { protocol = 1 }), default);
        await Wire.WriteAsync(commands, MessageKind.SelectSource, Wire.Encode(new SourceChoice(SourceKind.Window, 1).ToWire()), default);
        await Wire.WriteAsync(commands, MessageKind.Viewport, Wire.Encode(new Viewport(800, 600, 1, 60)), default);
        using var blocked = new DelayedStream(commands.ToArray());
        var session = host.RunSessionAsync(blocked, cancellation.Token);
        try
        {
            await Until(() => host.LatestViewport is not null && placement.Bounds.Size == new Size(800, 600));
            await cancellation.CancelAsync();
            await Until(() => host.Status.Devices == 0);
            Check(!session.IsCompleted && host.LatestViewport is null && placement.Bounds == Placement.Original,
                "revocation restores the window and clears the viewport before delayed I/O completes");
        }
        finally
        {
            blocked.Release.TrySetResult();
            try { await session.WaitAsync(TimeSpan.FromSeconds(4)); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }

        using var revoked = new CancellationTokenSource();
        clipboard.Revoke = revoked.Cancel;
        await Wire.WriteAsync(commands, MessageKind.Clipboard, Wire.Encode(new ClipboardMessage("fixture")), default);
        using var late = new DelayedStream(commands.ToArray());
        late.Release.TrySetResult();
        try { await host.RunSessionAsync(late, revoked.Token).WaitAsync(TimeSpan.FromSeconds(4)); }
        catch (OperationCanceledException) when (revoked.IsCancellationRequested) { }
        Check(revoked.IsCancellationRequested && clipboard.Writes == 0 && host.Status.Devices == 0,
            "revocation between clipboard subscription and text commit prevents the write");
    }

    // Both directions can finish after the transport receives cancellation.
    private sealed class DelayedStream(byte[] commands) : MemoryStream(commands, writable: false)
    {
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(Release.Task);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == Length) await Release.Task;
            return Read(buffer.Span);
        }
    }

    private sealed class RevokingClipboard : IClipboardAccess
    {
        internal Action? Revoke;
        internal int Writes;
        public uint SequenceNumber { get { Revoke?.Invoke(); return 1; } }
        public bool TryRead(out string? text) { text = null; return false; }
        public bool TryWrite(string text) { Writes++; return true; }
    }

    private sealed class Placement(uint windowId = 1) : ISharedWindowPlatform
    {
        internal static readonly Rectangle Original = new(20, 20, 640, 480);
        private readonly object gate = new();
        private Rectangle bounds = Original;
        internal bool Minimized, Closed;
        internal Rectangle Bounds { get { lock (gate) return bounds; } }
        public bool Available => true;
        public DesktopWindow? Resolve(uint id) => id == windowId && !Volatile.Read(ref Closed)
            ? new(id, "Test", "Test", "test", Bounds, (nint)id, 1) : null;
        public DesktopWindow? ResolveNormalForRestore(DesktopWindow saved) => Resolve(saved.Id);
        public bool RestoreNormalPlacement(DesktopWindow saved)
        {
            lock (gate) bounds = saved.Bounds;
            return true;
        }
        public bool CanResize(nint handle) => !Volatile.Read(ref Minimized);
        public uint Dpi(nint handle) => 96;
        public Rectangle WorkArea(nint handle) => new(0, 0, 1920, 1080);
        public bool Place(nint handle, Rectangle value, bool synchronous) { lock (gate) bounds = value; return true; }
    }

    private static async Task Until(Func<bool> complete)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!complete()) await Task.Delay(10, timeout.Token);
    }

    private sealed class Backend : IVirtualDisplayBackend
    {
        private int adds, removes, probes;
        private readonly object gate = new();
        private VirtualDisplayMode? mode;
        internal VirtualDisplayMode? Mode { get { lock (gate) return mode; } }
        public VirtualDisplayMode? ActivatedMode { get; init; }
        internal bool SupportsModeChange, FailConfirmation, FailRemoval;
        internal int Probes => Volatile.Read(ref probes);
        internal int Adds => Volatile.Read(ref adds);
        internal int Removes => Volatile.Read(ref removes);
        internal TaskCompletionSource? Activation;
        private Guid owner;
        public int WatchdogMilliseconds => 100;

        public async Task<string> AddAsync(Guid requestedOwner, VirtualDisplayMode mode, CancellationToken token)
        {
            mode.Validate();
            Check(owner == Guid.Empty, "only one fixture output is active");
            owner = requestedOwner;
            var activation = Volatile.Read(ref Activation);
            Interlocked.Increment(ref adds);
            if (activation is not null) await activation.Task.WaitAsync(token);
            lock (gate) this.mode = mode;
            return "fixture";
        }

        public Task<bool> TryChangeModeAsync(Guid owner, VirtualDisplayMode next, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Check(owner == this.owner, "a mode change addresses only the live fixture");
            Interlocked.Increment(ref probes);
            if (FailConfirmation) throw new IOException("The fixture mode readback failed.");
            if (SupportsModeChange) lock (gate) mode = next;
            return Task.FromResult(SupportsModeChange);
        }

        public ValueTask RemoveAsync(Guid requestedOwner)
        {
            Check(owner == requestedOwner, "removal targets the fixture session's owned output");
            if (Volatile.Read(ref FailRemoval)) throw new IOException("The generated removal is pending.");
            owner = Guid.Empty;
            lock (gate) mode = null;
            Interlocked.Increment(ref removes);
            return ValueTask.CompletedTask;
        }

        public void Ping() { }
        public void Dispose() { }
    }
}
