using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Drawing;
using System.Net;
using System.Net.Sockets;
using Sill.Windows.Desktop;
using Sill.Windows.Host;
using Sill.Windows.Protocol;
using Sill.Windows.Video;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class VirtualDesktopTests
{
    internal static async Task RunAsync()
    {
        DisplayPlacement();
        await DisplayServiceTests.RunAsync();
        PlacementLedger();
        MultiPeerViewports();
        await RetainedOutputAsync();
        await StagingSessionAsync();
        Check(VirtualDisplayDriver.Compatible([0, 2, 1, 1]) && VirtualDisplayDriver.Compatible([0, 2, 1, 0]) &&
            !VirtualDisplayDriver.Compatible([0, 3, 0, 0]) && !VirtualDisplayDriver.Compatible([0, 2, 1]), "SudoVDA protocol is validated before use");
        Guid owner = Guid.NewGuid();
        byte[] request = VirtualDisplayDriver.AddRequest(owner, new(1920, 1080));
        Check(request.Length == 56 && BinaryPrimitives.ReadInt32LittleEndian(request) == 1920 &&
            BinaryPrimitives.ReadInt32LittleEndian(request.AsSpan(4)) == 1080 &&
            BinaryPrimitives.ReadInt32LittleEndian(request.AsSpan(8)) == 60000 && new Guid(request.AsSpan(12, 16)) == owner,
            "SudoVDA ABI sizes, GUID layout and millihertz are correct");
        Check(request[41] == 0 && request[55] == 0, "driver monitor strings are terminated");
        byte[] modeRequest = VirtualDisplayDriver.ModeRequest(new(1600, 900));
        Check(modeRequest.Length == 220 && BinaryPrimitives.ReadUInt16LittleEndian(modeRequest.AsSpan(68)) == 220 &&
            BinaryPrimitives.ReadUInt32LittleEndian(modeRequest.AsSpan(72)) == 0x00580000 &&
            BinaryPrimitives.ReadInt32LittleEndian(modeRequest.AsSpan(172)) == 1600 &&
            BinaryPrimitives.ReadInt32LittleEndian(modeRequest.AsSpan(176)) == 900 &&
            BinaryPrimitives.ReadInt32LittleEndian(modeRequest.AsSpan(184)) == 60 &&
            modeRequest.AsSpan(76, 16).IndexOfAnyExcept((byte)0) < 0,
            "owned source mode writes only dimensions and refresh rate using the Windows DEVMODE layout");
        byte[] paths = new byte[144];
        BinaryPrimitives.WriteInt64LittleEndian(paths, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(paths.AsSpan(8), 42);
        BinaryPrimitives.WriteInt64LittleEndian(paths.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(paths.AsSpan(28), 77);
        BinaryPrimitives.WriteInt64LittleEndian(paths.AsSpan(72), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(paths.AsSpan(80), 9);
        BinaryPrimitives.WriteInt64LittleEndian(paths.AsSpan(92), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(paths.AsSpan(100), 77);
        byte[]? sourceName = VirtualDisplayDriver.SourceNameRequest(paths, 1, 77);
        Check(sourceName is { Length: 84 } && BinaryPrimitives.ReadInt64LittleEndian(sourceName.AsSpan(8)) == 1 &&
            BinaryPrimitives.ReadUInt32LittleEndian(sourceName.AsSpan(16)) == 42 &&
            VirtualDisplayDriver.SourceNameRequest(paths, 3, 77) is null,
            "driver output resolves by both adapter and target without selecting another display");
        paths.AsSpan(0, 12).CopyTo(paths.AsSpan(72));
        Check(VirtualDisplayDriver.SourceNameRequest(paths, 1, 77) is null,
            "a driver output cloned from a physical display is rejected for staging");
        var physical = new DesktopDisplay[] { new("primary", "Primary", new(0, 0, 1920, 1080), true, 1),
            new("other", "Other", new(1920, 0, 1920, 1080), false, 2) };
        var pending = VirtualDesktopStops.Build(physical, true, null);
        Check(pending.Count == 3 && pending[0] == physical[0] && pending[1] == physical[1] &&
            pending[^1] is { Id: VirtualDesktopStops.Choice, Handle: 0, Name: "Virtual Desktop" },
            "virtual desktop is the last selectable stop before its output exists");
        var actual = physical.Append(new DesktopDisplay("owned", "Driver output", new(3840, 0, 1280, 720), false, 3)).ToArray();
        Check(VirtualDesktopStops.Build(actual, true, null, physical).SequenceEqual(pending) &&
            VirtualDesktopStops.Build(actual, false, null, physical).SequenceEqual(physical),
            "an unverified output cannot leak into the desktop list during attachment");
        var ready = VirtualDesktopStops.Build(actual, true, "OWNED");
        var moved = physical[1] with { Bounds = new(-1920, 0, 1920, 1080) };
        Check(VirtualDesktopStops.Resolve([moved, physical[0]], physical[1]) == moved &&
            VirtualDesktopStops.Resolve(ready, pending[^1]) == ready[^1],
            "selection follows a reordered monitor and a pending virtual display through activation");
        Check(VirtualDesktopStops.Resolve([physical[0]], physical[1]) is null &&
            VirtualDesktopStops.Resolve([physical[1] with { Handle = 4 }], physical[1]) is null &&
            VirtualDesktopStops.Resolve(physical, ready[^1]) is null,
            "a missing output or reused display name cannot redirect the current share");
        Check(ready.Count == 3 && ready[^1].Handle == 3 && ready[^1].Id == VirtualDesktopStops.Choice &&
            ready[1] == physical[1] && VirtualDesktopStops.Build(actual, false, "owned").SequenceEqual(physical),
            "owned display preserves its final position and leaves physical displays unchanged");
        Check(VirtualDisplayMode.FromViewport(9000, 100, 2) == new VirtualDisplayMode(4096, 480), "virtual display dimensions are bounded");
        var phone = VirtualDisplayMode.ForViewer(new(393, 810, 0.75, 120, new(393, 852)), 2, 120, true, false);
        Check(phone.Width == 640 && phone.Height == 1386 &&
            new VirtualDisplayMode(1920, 1080).CaptureScale(3840, 2160) == .5 &&
            new VirtualDisplayMode(1920, 1080).CaptureScale(880, 700) == 1,
            "a phone stage stays small and Windows mode substitutions cannot increase the stream budget");
        Check(phone.Fps == 60 && phone.Width * phone.Height <= 1920 * 1080 && phone.Height <= 1920 &&
            Math.Abs(phone.Width * 852 - phone.Height * 393) < 1800, "phone uses the available room once and stays within a 60 Hz pixel budget");
        Check(VirtualDisplayMode.ForViewer(new(1366, 1024, 1, 120), 2, 120, true, false) == new VirtualDisplayMode(1366, 1024),
            "a host's 2x capture limit is not a request to quadruple the pixel count");
        Check(VirtualDisplayMode.ForViewer(new(1366, 1024, 1, 120), 2, 120, true, true) == new VirtualDisplayMode(2732, 2048, 120),
            "an explicit high resolution host setting permits 2x and 120 Hz");
        Check(VirtualDisplayMode.FromViewport(1366, 1024, 2, 120, true) == new VirtualDisplayMode(2732, 2048, 120),
            "landscape iPad does not inflate to a full 4K staging surface");
        Check(VirtualDisplayMode.FromViewport(1024, 1366, 2, 120, true) == new VirtualDisplayMode(2048, 2732, 120),
            "portrait iPad keeps its orientation and requested pixel dimensions");
        var large = VirtualDisplayMode.FromViewport(2400, 1800, 2, 120, true);
        Check(large.Width * large.Height <= 3840 * 2160 && Math.Abs(large.Width * 3 - large.Height * 4) <= 8,
            "large tablet uses a proportionally reduced display");
        var stale = TimeSpan.FromSeconds(3);
        Check(GraphicsCaptureWorker.CanResizePool(CaptureTargetKind.Window, 1080, 1920) &&
            !GraphicsCaptureWorker.CanResizePool(CaptureTargetKind.Window, 0, 0) &&
            !GraphicsCaptureWorker.CanResizePool(CaptureTargetKind.Window, 8192, 8192) &&
            !GraphicsCaptureWorker.CanResizePool(CaptureTargetKind.VirtualMonitor, 800, 600), "only valid window frames resize an active capture pool");
        Check(GraphicsCaptureWorker.CaptureStalled(CaptureTargetKind.VirtualMonitor, true, stale) &&
            !GraphicsCaptureWorker.CaptureStalled(CaptureTargetKind.VirtualMonitor, true, TimeSpan.FromMilliseconds(2900)) &&
            !GraphicsCaptureWorker.CaptureStalled(CaptureTargetKind.Window, true, stale) &&
            !GraphicsCaptureWorker.CaptureStalled(CaptureTargetKind.Monitor, true, stale) &&
            GraphicsCaptureWorker.CaptureStalled(CaptureTargetKind.Monitor, false, stale),
            "only a virtual monitor switches capture paths after a stalled first frame");
        var backend = new FakeBackend();
        int opens = 0;
        await using (var desktop = new VirtualDesktop(() => { Interlocked.Increment(ref opens); return backend; }))
        {
            desktop.SetDesired(null);
            Check(opens == 0 && backend.Operations.IsEmpty, "off-by-default creates no display or driver handle");
            desktop.SetDesired(new(1280, 720));
            await Until(() => desktop.DisplayName == "owned");
            Check(opens == 1 && backend.Current != Guid.Empty, "explicit request creates one owned output");
            Guid first = backend.Current;
            desktop.SetDesired(new(1920, 1080));
            await Until(() => backend.Adds == 2 && desktop.DisplayName == "owned");
            Check(backend.Current == first && backend.Operations.ToArray().Count(value => value == "remove") == 1,
                "resolution change removes and recreates only the same session output");
            backend.FailRemove = 1;
            desktop.SetDesired(null);
            await Until(() => backend.Removes >= 2 && backend.Current == Guid.Empty);
            Check(backend.Operations.Contains("remove-failed") && desktop.DisplayName is null, "transient removal failure is retried and sharing stops");
        }
        var broken = new FakeBackend { FailAdd = true };
        await using (var desktop = new VirtualDesktop(() => broken))
        {
            desktop.SetDesired(new(1280, 720));
            await Until(() => desktop.Error != null && broken.Removes == 1);
            Check(desktop.DisplayName is null && broken.Current == Guid.Empty && broken.Removes == 1,
                "partial creation is cleaned up and failure remains visible");
            int adds = broken.Adds;
            await Task.Delay(150);
            Check(broken.Adds == adds, "failed creation does not repeatedly change display topology");
            desktop.SetDesired(null);
            broken.FailAdd = false;
            desktop.SetDesired(new(1280, 720));
            await Until(() => desktop.DisplayName != null);
        }
        Check(broken.Current == Guid.Empty && broken.Disposed, "shutdown removes the owned output and closes its driver handle");
        var interrupted = new FakeBackend { FailAdd = true, FailRemove = 1 };
        await using (var desktop = new VirtualDesktop(() => interrupted, keepActiveMode: true))
        {
            desktop.SetDesired(new(1280, 720));
            await Until(() => interrupted.Removes == 1 && !desktop.AwaitingIdentity);
            Check(interrupted.Adds == 1 && interrupted.Current == Guid.Empty &&
                desktop.Error?.Contains("Injected creation failure") == true, "retry cleanup without reattaching or losing the first error");
        }
        await PendingRemovalAsync();
        var delayed = new FakeBackend { AddGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using (var desktop = new VirtualDesktop(() => delayed))
        {
            desktop.SetDesired(new(1280, 720));
            await Until(() => delayed.Adds == 1);
            desktop.SetDesired(null);
            await Until(() =>
            {
                Check(desktop.DisplayName is null, "a superseded creation is never exposed for capture");
                return delayed.Removes == 1;
            });
            Check(desktop.DisplayName is null && delayed.Current == Guid.Empty && !delayed.AddGate.Task.IsCompleted,
                "disconnect cancels pending display activation without waiting for Windows");
            delayed.AddGate.SetResult();
            desktop.SetDesired(new(1280, 720));
            await Until(() => desktop.DisplayName == "owned");
            Check(delayed.Adds == 2 && delayed.Removes == 1, "the next session can attach after cancellation");
        }
        var cancelled = new FakeBackend { AddGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using (var desktop = new VirtualDesktop(() => cancelled))
        {
            desktop.SetDesired(new(1280, 720));
            await Until(() => cancelled.Adds == 1);
        }
        Check(cancelled.Current == Guid.Empty && cancelled.Disposed,
            "shutdown during display activation removes the partially created owned output");
        var retained = new FakeBackend();
        bool allowRemoval = false;
        await using (var desktop = new VirtualDesktop(() => retained, () => Volatile.Read(ref allowRemoval)))
        {
            desktop.SetDesired(new(1280, 720));
            await Until(() => desktop.DisplayName != null);
            desktop.SetDesired(null);
            await Until(() => desktop.Error != null);
            Check(retained.Current != Guid.Empty && desktop.DisplayName is null && desktop.OwnedDisplayName == "owned",
                "output is retained and sharing pauses until the staged window can be restored");
            Volatile.Write(ref allowRemoval, true);
            await Until(() => retained.Current == Guid.Empty);
        }

        var stuck = new FakeBackend();
        await using (var desktop = new VirtualDesktop(() => stuck, () => false))
        {
            desktop.SetDesired(new(1280, 720));
            await Until(() => desktop.DisplayName == "owned");
            desktop.SetDesired(null);
            await Until(() => desktop.Error != null);
            Check(stuck.Current != Guid.Empty && desktop.DisplayName is null, "busy windows get time to restore before unplug");
            await Until(() => stuck.Current == Guid.Empty);
            Check(stuck.Removes == 1 && desktop.Error is null, "a busy window cannot hold the display after sharing ends");
            desktop.SetDesired(new(1280, 720));
            await Until(() => desktop.DisplayName == "owned");
        }
        Check(stuck.Current == Guid.Empty && stuck.Removes == 2, "shutdown releases the owned monitor even if restoration is blocked");
    }

    private static async Task PendingRemovalAsync()
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new FakeBackend { RemoveGate = first, FailRemove = 1 };
        bool restore = true;
        await using (var desktop = new VirtualDesktop(() => output, () => Volatile.Read(ref restore), keepActiveMode: true))
        {
            desktop.SetDesired(new(1280, 720));
            await Until(() => desktop.DisplayName == "owned");
            desktop.SetDesired(null);
            await Until(() => Volatile.Read(ref output.RemoveAttempts) == 1);
            desktop.SetDesired(new(1280, 720));
            Volatile.Write(ref restore, false);
            output.RemoveGate = second;
            first.SetResult();
            await Until(() => Volatile.Read(ref output.RemoveAttempts) == 2);
            Check(output.Adds == 1 && output.Current != Guid.Empty && desktop.DisplayName is null && desktop.Busy,
                "a reconnect cannot reclaim or replace an output while PnP removal is pending");
            second.SetResult();
            await Until(() => output.Adds == 2 && desktop.DisplayName == "owned");
            Check(output.Removes == 1 && output.Operations.Contains("remove-failed"),
                "removal is retried before the next attachment even if restoration later becomes unavailable");
        }

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = new FakeBackend { RemoveGate = gate };
        var owner = new VirtualDesktop(() => closing);
        owner.SetDesired(new(1280, 720));
        await Until(() => owner.DisplayName == "owned");
        owner.SetDesired(null);
        await Until(() => Volatile.Read(ref closing.RemoveAttempts) == 1);
        Task shutdown = owner.DisposeAsync().AsTask();
        Task repeated = owner.DisposeAsync().AsTask();
        owner.SetDesired(new(1920, 1080));
        Check(!shutdown.IsCompleted && !repeated.IsCompleted && closing.Adds == 1,
            "shutdown waits for pending removal and rejects a new session");
        gate.SetResult();
        await Task.WhenAll(shutdown, repeated);
        Check(closing.Removes == 1 && closing.Adds == 1 && closing.Disposed,
            "shutdown completes only after the in-flight removal and closes its backend");
    }

    private static async Task RetainedOutputAsync()
    {
        var output = new FakeBackend { ActivatedMode = new(1920, 1080, 59) };
        bool restoring = true;
        await using var desktop = new VirtualDesktop(() => output, () => !Volatile.Read(ref restoring), keepActiveMode: true);
        desktop.SetDesired(new(1280, 720));
        await Until(() => desktop.DisplayName == "owned");
        desktop.SetDesired(null);
        await Task.Delay(140);
        Check(desktop.Error is null && desktop.DisplayName is null && desktop.OwnedMode.HasValue,
            "brief transport loss hides the display but allows a reconnect");
        desktop.SetDesired(new(900, 1200));
        Check(desktop.DisplayMode == output.ActivatedMode, "rotation on reconnect does not change the display");
        desktop.SetDesired(null);
        await Until(() => desktop.Error is not null);
        desktop.SetDesired(new(720, 1280, 120));
        Check(desktop.DisplayMode == output.ActivatedMode && desktop.Error is null,
            "a viewer joining during restoration immediately reuses the confirmed Windows mode");
        Volatile.Write(ref restoring, false);
        desktop.SetDesired(null);
        await Until(() => output.Removes == 1);
        Check(output.Adds == 1 && !output.Operations.Contains("change"), "handover uses one output without changing mode");
    }

    private static async Task StagingSessionAsync()
    {
        var output = new FakeBackend();
        var placement = new FakePlacement { FrameInsets = new(7, 0, 7, 7) };
        placement.Window = placement.Window with { VisibleBounds = new Rectangle(47, 40, 626, 473) };
        var original = placement.Window;
        await using var host = new StreamHost("Test host", "unused", true, () => [], audioCapability: false,
            windowFixture: placement, displayFixture: () => output);
        host.ChangeSettings(new(null, null, null, null, null, VirtualDisplay: true));
        host.SetSharingPaused(true);
        host.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        foreach (var kind in new[] { MessageKind.PairRequest, MessageKind.Ping, MessageKind.Hello })
        {
            using var probe = new MemoryStream();
            await Wire.WriteAsync(probe, kind, Wire.Encode(new { protocol = 2 }), ct);
            probe.Position = 0;
            await host.RunSessionAsync(probe, ct);
            Check(host.Status.Devices == 0 && output.Adds == 0, "pairing, probes and invalid greetings cannot activate a display");
        }

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var viewer = new TcpClient();
        await viewer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, ct);
        using var server = await listener.AcceptTcpClientAsync(ct);
        var session = host.RunSessionAsync(server.GetStream(), ct);
        var stream = viewer.GetStream();
        try
        {
            await Wire.WriteAsync(stream, MessageKind.Hello, Wire.Encode(new { protocol = 1 }), ct);
            await Until(() => output.Adds == 1);
            Check(host.SharingPaused && placement.Places == 0 && output.Requested == new VirtualDisplayMode(1920, 1080),
                "a paused viewer gets one staging output before selecting an app, without moving a window");
            host.ChangeSettings(new(null, null, null, null, null, VirtualDesktop: false, VirtualDisplay: false));
            await Task.Delay(300, ct);
            Check(output.Adds == 1 && output.Removes == 0 && placement.Places == 0,
                "temporarily disabling both sharing options retains the blank display for the session");
            host.ChangeSettings(new(null, null, null, null, null, VirtualDisplay: true));
            host.SetSharingPaused(false);
            await Wire.WriteAsync(stream, MessageKind.Viewport, Wire.Encode(new Viewport(1200, 900, 1.5, 60)), ct);
            await SelectAsync(SourceKind.Window);
            await Until(() => placement.Window.CaptureBounds == new Rectangle(4096, 0, 800, 600));
            await SelectAsync(SourceKind.None);
            await Until(() => placement.Window == original);
            await SelectAsync(SourceKind.Desktop);
            await Wire.WriteAsync(stream, MessageKind.Viewport, Wire.Encode(new Viewport(1000, 2000, 1, 120)), ct);
            await SelectAsync(SourceKind.Window);
            await Until(() => placement.Window.CaptureBounds == new Rectangle(4096, 0, 540, 1080));
            host.SetSharingPaused(true);
            Check(placement.Window == original, "pausing restores the visible app and its outer frame");
            host.SetSharingPaused(false);
            await Until(() => placement.Window.CaptureBounds == new Rectangle(4096, 0, 540, 1080));
        }
        finally
        {
            await timeout.CancelAsync();
            try { await session; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
        await Until(() => output.Removes == 1);
        Check(output.Adds == 1 && !output.Operations.Contains("change") && placement.Window == original &&
            !placement.Tracked && host.Status.Devices == 0,
            "blank selection, desktop switching, scaled app frames and pause use a single fixed display until final cleanup");

        ValueTask SelectAsync(SourceKind kind) => Wire.WriteAsync(stream, MessageKind.SelectSource,
            Wire.Encode(new SourceChoice(kind, 1).ToWire()), ct);
    }

    private static void DisplayPlacement()
    {
        DesktopDisplay[] monitors = [
            new("upper", "Upper", new(0, -1080, 1920, 1080), false, 1),
            new("primary", "Main", new(0, 0, 1920, 1080), true, 2),
            new("bottom", "Lower", new(-1600, 1080, 1600, 900), false, 3),
            new("owned", "Virtual", new(4200, -1200, 1280, 720), false, 4)
        ];
        Check(VirtualDisplayDriver.DisplayPosition(monitors, "owned", 720, false) == new Point(1920, 180),
            "center on the lower right edge without intersecting a monitor");
        Check(VirtualDisplayDriver.DisplayPosition(monitors, "primary", 720, true) is null &&
            VirtualDisplayDriver.DisplayPosition(monitors, "gone", 720, true) is null,
            "never reposition the primary or a missing display");
        monitors[3] = monitors[3] with { Bounds = new Rectangle(1920, 180, 1280, 720) };
        Check(VirtualDisplayDriver.DisplayPosition(monitors, "owned", 720, false) is null,
            "an aligned virtual display needs no position change");
        Check(!VirtualDisplayDriver.Separated(monitors, "owned") &&
            VirtualDisplayDriver.DisplayPosition(monitors, "owned", 720, true) == new Point(2944, 180),
            "the default position leaves room between the display and all physical monitors");
        monitors[3] = monitors[3] with { Bounds = new Rectangle(1920, 1080, 1280, 720) };
        Check(!VirtualDisplayDriver.Separated(monitors, "owned"), "a single touching corner is not an isolated display");
        monitors[3] = monitors[3] with { Bounds = new Rectangle(2944, 180, 1280, 720) };
        Check(VirtualDisplayDriver.Separated(monitors, "owned") &&
            VirtualDisplayDriver.DisplayPosition(monitors, "owned", 720, true) is null,
            "an isolated monitor is never repositioned");
        Check(VirtualDisplayDriver.Separated([monitors[3] with { Primary = true }], "owned"),
            "a sole headless display requires no gap");
        Check(VirtualDisplayDriver.StandardMode(new(720, 1560, 60)) == new VirtualDisplayMode(1920, 1080) &&
            VirtualDisplayDriver.StandardMode(new(2732, 2048, 120)) == new VirtualDisplayMode(3840, 2160, 120),
            "phone staging uses a fixed full HD display unless higher resolution was requested");
        var mode = VirtualDisplayDriver.ModeRequest(new(1280, 1440));
        VirtualDisplayDriver.SetPosition(mode, new(1920, -180));
        Check(BinaryPrimitives.ReadUInt32LittleEndian(mode.AsSpan(72)) == 0x00580020 &&
            BinaryPrimitives.ReadInt32LittleEndian(mode.AsSpan(76)) == 1920 &&
            BinaryPrimitives.ReadInt32LittleEndian(mode.AsSpan(80)) == -180 &&
            VirtualDisplayDriver.ModeMatches(mode, new(1280, 1440)), "signed position preserves the requested mode");
    }

    private static void PlacementLedger()
    {
        var normal = new Rectangle(-1800, -50, 800, 600);
        var monitor = new Rectangle(-1920, -100, 1920, 1080);
        var work = new Rectangle(-1880, -70, 1880, 1050);
        Check(SharedWindowSize.NormalPlacementBounds(normal, monitor, work, false) == new Rectangle(-1760, -20, 800, 600) &&
            SharedWindowSize.NormalPlacementBounds(normal, monitor, work, true) == normal,
            "normal placement coordinates account for left and top workspace offsets while tool windows use screen coordinates");
        var platform = new FakePlacement();
        var original = platform.Window.Bounds;
        var ledger = new SharedWindowSize(platform);
        var viewport = new Sill.Windows.Protocol.Viewport(800, 600, 1, 60);
        var area = new Rectangle(1920, 0, 1280, 720);
        ledger.Apply(1, viewport);
        ledger.Apply(1, viewport, area);
        Check(ledger.HasStage && area.Contains(platform.Window.Bounds), "staging shares the normal resize ledger and moves into owned bounds");
        Check(ledger.Restore() && platform.Window.Bounds == original && platform.LastSynchronous,
            "staging restores the original physical position before output removal");

        var framed = new FakePlacement { FrameInsets = new Rectangle(7, 0, 7, 7) };
        framed.Window = framed.Window with { VisibleBounds = new Rectangle(47, 40, 626, 473) };
        var framedOriginal = framed.Window.Bounds;
        var framedLedger = new SharedWindowSize(framed);
        var negativeArea = new Rectangle(-1920, -100, 1000, 700);
        framedLedger.Apply(1, viewport, negativeArea);
        Check(framed.Window.CaptureBounds == new Rectangle(-1920, -100, 800, 600) &&
            framed.Window.Bounds == new Rectangle(-1927, -100, 814, 607) && framedLedger.IsWithin(1, negativeArea),
            "staging fits visible frame while allowing invisible margins outside the output");
        Check(framedLedger.Restore() && framed.Window.Bounds == framedOriginal,
            "visible-frame sizing restores the original outer placement");
        framedLedger.Apply(1, viewport with { Width = 16384, Height = 16384 }, negativeArea);
        Check(framed.Window.CaptureBounds == new Rectangle(-1920, -100, 700, 700) && framedLedger.IsWithin(1, negativeArea),
            "oversized viewport preserves its aspect ratio inside the stage");
        Check(framedLedger.Restore() && framed.Window.Bounds == framedOriginal, "clamped placement restores outer frame");
        ledger.Apply(1, viewport, area);
        var local = new Rectangle(10, 40, 700, 500);
        platform.Window = platform.Window with { Bounds = local };
        ledger.Apply(1, viewport, area);
        Check(platform.Window.Bounds == local && ledger.Restore() && platform.Window.Bounds == local,
            "local movement stops automatic staging and remains unchanged on teardown");
        ledger.Apply(1, viewport, area);
        platform.BlockRestore = true;
        Check(!ledger.Restore() && ledger.HasStage, "busy window retains its restoration ledger");
        platform.BlockRestore = false;
        Check(ledger.Restore() && platform.Window.Bounds == local, "restoration retries safely when the window responds");
        ledger.Apply(1, viewport, area);
        platform.Window = platform.Window with { ProcessId = 999 };
        var reused = platform.Window.Bounds;
        Check(ledger.Restore() && platform.Window.Bounds == reused, "reused window identifiers never move another process's window");

        var retry = new FakePlacement { FailPlacement = true };
        var retries = new SharedWindowSize(retry);
        retries.Apply(1, viewport);
        retry.FailPlacement = false;
        retries.Apply(1, viewport);
        Check(retry.Places == 2 && retry.Window.Bounds.Size == new Size(800, 600),
            "an identical viewport retries a failed placement");
        Check(retries.Restore() && retry.Window.Bounds == original, "a retried placement retains its original frame");

        var constrained = new FakePlacement { Minimum = new Size(1000, 700) };
        var minima = new SharedWindowSize(constrained);
        minima.Apply(1, viewport);
        minima.Apply(1, viewport with { Width = 1200, Height = 800 });
        Check(constrained.Window.Bounds.Size == new Size(1200, 800),
            "application minimum dimensions do not prevent later viewport resizing");
        constrained.Minimum = Size.Empty;
        Check(minima.Restore() && constrained.Window.Bounds == original,
            "the actual constrained size retains its original placement for restoration");

        var queued = new FakePlacement { DeferPlacement = true };
        var asynchronous = new SharedWindowSize(queued);
        asynchronous.Apply(1, viewport);
        asynchronous.Apply(1, viewport with { Width = 900 });
        queued.Commit();
        asynchronous.Apply(1, viewport with { Width = 1000 });
        queued.Commit();
        Check(queued.Window.Bounds.Size == new Size(1000, 600) && asynchronous.Restore() && queued.Window.Bounds == original,
            "queued placements remain resizable and restore even while earlier writes have not run");

        var queuedMinimum = new FakePlacement { DeferPlacement = true, Minimum = new Size(1000, 700) };
        var delayedMinimum = new SharedWindowSize(queuedMinimum);
        delayedMinimum.Apply(1, viewport);
        queuedMinimum.Commit();
        delayedMinimum.Apply(1, viewport with { Width = 1200, Height = 800 });
        queuedMinimum.Commit();
        Check(queuedMinimum.Window.Bounds.Size == new Size(1200, 800),
            "a queued application minimum is accepted as the placement read-back");
        queuedMinimum.Minimum = Size.Empty;
        Check(delayedMinimum.Restore() && queuedMinimum.Window.Bounds == original,
            "a delayed constrained placement restores the original frame");

        var reusedPlatform = new FakePlacement();
        var reusedLedger = new SharedWindowSize(reusedPlatform);
        reusedLedger.Apply(1, viewport);
        int writes = reusedPlatform.Places;
        reusedPlatform.Window = reusedPlatform.Window with { ProcessId = 999 };
        reusedLedger.Apply(1, viewport with { Width = 1100 });
        Check(reusedPlatform.Places == writes && reusedLedger.Restore(),
            "a reused window identifier cannot receive a later queued resize");

        var recycled = new FakePlacement();
        var recycledLedger = new SharedWindowSize(recycled);
        recycledLedger.Apply(1, viewport, area);
        recycled.Generation++;
        var replacement = recycled.Window.Bounds;
        writes = recycled.Places;
        recycledLedger.Apply(1, viewport with { Width = 1100 }, area);
        Check(recycled.Places == writes && recycledLedger.Restore() && recycled.Window.Bounds == replacement,
            "a replacement window with the same handle and process cannot inherit a placement ledger");
        recycledLedger.Apply(1, viewport with { Width = 900 }, area);
        recycled.Generation++;
        writes = recycled.Places;
        Check(recycledLedger.Restore() && recycled.Places == writes && !recycledLedger.HasStage,
            "restoration discards a destroyed window's ledger even when its handle and process are reused");

        var deniedTracking = new FakePlacement { AllowTracking = false };
        var deniedLedger = new SharedWindowSize(deniedTracking);
        deniedLedger.Apply(1, viewport, area);
        Check(deniedTracking.Places == 0 && !deniedLedger.HasStage,
            "a window that cannot be tracked receives no placement");
        deniedTracking.AllowTracking = true;
        deniedTracking.FailPlacement = true;
        deniedLedger.Apply(1, viewport, area);
        Check(!deniedTracking.Tracked && !deniedLedger.HasStage,
            "a failed first placement releases its window lifetime marker");
        deniedTracking.FailPlacement = false;
        deniedLedger.Apply(1, viewport, area);
        Check(deniedTracking.Tracked && deniedLedger.Restore() && !deniedTracking.Tracked,
            "successful restoration releases its window lifetime marker");

        deniedLedger.Apply(1, viewport, area);
        deniedTracking.Resizable = false;
        Check(!deniedLedger.RestoreAfterSharing() && deniedTracking.Tracked,
            "a denied final restoration retains tracking until the owner finishes cleanup");
        writes = deniedTracking.Places;
        deniedLedger.Release();
        Check(!deniedTracking.Tracked && !deniedLedger.HasStage && deniedTracking.Places == writes,
            "final release removes tracking without making another placement attempt");

        var unavailable = new FakePlacement { IsAvailable = false };
        var gated = new SharedWindowSize(unavailable);
        gated.Apply(1, viewport, area);
        Check(unavailable.Places == 0 && !gated.HasStage, "an unavailable desktop receives no window placement");
        unavailable.IsAvailable = true;
        gated.Apply(1, viewport, area);
        unavailable.Selectable = false;
        unavailable.Resizable = false;
        Check(!gated.Restore() && gated.HasStage, "a minimized or maximized staged window retains its restoration ledger");
        Check(!gated.RestoreAfterSharing() && gated.HasStage,
            "a final restoration with unavailable normal placement retains its ledger");
        unavailable.Resizable = true;
        unavailable.IsAvailable = false;
        Check(!gated.Restore() && gated.HasStage, "a locked desktop retains its staged window until restoration is possible");
        unavailable.IsAvailable = true;
        Check(gated.Restore() && unavailable.Window.Bounds == original,
            "a hidden staged window returns to its physical placement without rejoining the selectable catalog");
    }

    private static void MultiPeerViewports()
    {
        var peers = new HostViewports<int>();
        var first = new Sill.Windows.Protocol.Viewport(800, 600, 1, 60);
        var second = first with { Width = 1000, Scale = 2 };
        Check(peers.TryUpdate(1, first, true, out bool restore) && !restore && peers.Latest == first,
            "the first valid peer viewport controls window sizing");
        Check(peers.TryUpdate(2, second, true, out restore) && !restore && peers.Latest == second,
            "a second peer's latest viewport controls shared window resizing");
        var off = first with { Scale = null };
        Check(peers.TryUpdate(3, off with { Width = 900 }, true, out restore) && !restore,
            "a viewer that never requested text scaling cannot restore another viewer's fit");
        Check(peers.TryUpdate(1, off, true, out restore) && restore && peers.Latest == off,
            "turning a peer's own text scaling off requests restoration immediately");
        Check(!peers.TryUpdate(2, second with { Width = double.NaN }, true, out restore) && !restore && peers.Latest == off,
            "malformed viewport dimensions preserve the last accepted sizing state");
        Check(!peers.TryUpdate(2, second, false, out restore) && !restore && peers.Latest == off,
            "a locked or paused desktop refuses viewport ownership changes");
        Check(peers.TryUpdate(2, second, true, out restore) && !restore,
            "a previously refused viewport is accepted when desktop access returns");
        peers.Remove(2);
        Check(peers.Latest == off, "a departing sizing owner returns control to the most recent remaining viewer");
        peers.Remove(3);
        Check(peers.Latest == off, "a departing non-owner leaves the sizing owner unchanged");
        Check(peers.TryUpdate(2, off, true, out restore) && !restore,
            "a new connection cannot inherit a departed peer's scaling history");
        peers.Remove(2);
        peers.Remove(1);
        Check(peers.Latest is null, "removing the last viewport clears sizing ownership");
        peers.Clear();
        Check(peers.Latest is null, "the final disconnect clears sizing state for the next session");
    }

    private sealed class FakePlacement : ISharedWindowPlatform
    {
        internal DesktopWindow Window = new(1, "Test window", "Test app", "test.app", new(40, 40, 640, 480), 7, 8);
        internal bool LastSynchronous, BlockRestore;
        internal bool FailPlacement, DeferPlacement;
        internal int Places;
        internal Size Minimum;
        internal Rectangle FrameInsets;
        private Rectangle? pending;
        internal bool IsAvailable = true, Resizable = true, Selectable = true;
        internal int Generation;
        private int? trackedGeneration;
        internal bool AllowTracking = true;
        internal bool Tracked => trackedGeneration == Generation;
        public bool Available => IsAvailable;
        public DesktopWindow? Resolve(uint id) => Selectable && id == Window.Id ? Window : null;
        public DesktopWindow? ResolveForRestore(DesktopWindow saved) => saved.Id == Window.Id ? Window : null;
        public bool TryTrack(DesktopWindow window) { if (!AllowTracking) return false; trackedGeneration = Generation; return true; }
        public bool IsTracked(DesktopWindow window) => Tracked;
        public void Release(DesktopWindow window) { if (Tracked) trackedGeneration = null; }
        public bool CanResize(nint handle) => Resizable;
        public uint Dpi(nint handle) => 96;
        public Rectangle WorkArea(nint handle) => new(0, 0, 1920, 1040);
        public bool Place(nint handle, Rectangle bounds, bool synchronous)
        {
            Places++;
            if (FailPlacement) return false;
            if (synchronous && BlockRestore) return false;
            LastSynchronous = synchronous;
            bounds.Size = new(Math.Max(bounds.Width, Minimum.Width), Math.Max(bounds.Height, Minimum.Height));
            if (!synchronous && DeferPlacement) pending = bounds;
            else { pending = null; SetBounds(bounds); }
            return true;
        }
        private void SetBounds(Rectangle bounds)
        {
            Rectangle? visible = FrameInsets == Rectangle.Empty ? null : new Rectangle(bounds.Left + FrameInsets.Left,
                bounds.Top + FrameInsets.Top, bounds.Width - FrameInsets.Left - FrameInsets.Width,
                bounds.Height - FrameInsets.Top - FrameInsets.Height);
            Window = Window with { Bounds = bounds, VisibleBounds = visible };
        }
        internal void Commit() { if (pending is { } bounds) SetBounds(bounds); pending = null; }
    }

    private static async Task Until(Func<bool> complete)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!complete()) await Task.Delay(20, timeout.Token);
    }

    private sealed class FakeBackend : IVirtualDisplayBackend
    {
        public VirtualDisplayMode? ActivatedMode { get; init; }
        internal VirtualDisplayMode? Requested;
        internal readonly ConcurrentQueue<string> Operations = new();
        internal Guid Current;
        internal int Adds, Removes, FailRemove, RemoveAttempts;
        internal bool FailAdd, Disposed;
        internal TaskCompletionSource? AddGate;
        internal TaskCompletionSource? RemoveGate;
        public int WatchdogMilliseconds => 100;
        public async Task<string> AddAsync(Guid owner, VirtualDisplayMode mode, CancellationToken token)
        {
            mode.Validate(); token.ThrowIfCancellationRequested();
            if (Current != Guid.Empty) throw new InvalidOperationException("An owned display already exists.");
            Requested = mode;
            Current = owner; Adds++; Operations.Enqueue("add");
            if (FailAdd) throw new IOException("Injected creation failure.");
            if (AddGate is not null) await AddGate.Task.WaitAsync(token);
            return "owned";
        }
        public Task<bool> TryChangeModeAsync(Guid owner, VirtualDisplayMode mode, CancellationToken token)
        {
            Operations.Enqueue("change");
            return Task.FromResult(false);
        }
        public async ValueTask RemoveAsync(Guid owner)
        {
            Interlocked.Increment(ref RemoveAttempts);
            var wait = RemoveGate;
            if (wait is not null) await wait.Task;
            Check(owner == Current || Current == Guid.Empty, "controller never removes a foreign display");
            if (FailRemove > 0) { FailRemove--; Operations.Enqueue("remove-failed"); throw new IOException("Injected removal failure."); }
            if (Current != Guid.Empty) { Current = Guid.Empty; Removes++; Operations.Enqueue("remove"); }
        }
        public void Ping() => Operations.Enqueue("ping");
        public void Dispose() { Disposed = true; }
    }
}
