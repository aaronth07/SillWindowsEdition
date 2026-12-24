using System.Drawing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sill.Windows.Desktop;
using Sill.Windows.Host;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Viewer;

namespace Sill.Windows.UiTests;

public sealed partial class TestApplication
{
    internal static bool ResizeLoopbackHarness;

    // The real TLS, viewer, host and generated video paths use an in-memory window
    // placement ledger and display backend. The only HWND belongs to the cloaked viewer.
    private static async Task CheckResizeLoopbackAsync(string output, string state, string encoder)
    {
        Directory.CreateDirectory(output);
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var hostIdentity = HostIdentity.CreateEphemeral();
        using var viewerIdentity = HostIdentity.CreateEphemeral();
        using var pairing = new PairingManager(hostIdentity, null, "Synthetic resize host");
        var placement = new LoopbackWindowPlacement();
        var display = new LoopbackDisplayBackend(placement);
        int port = 0;
        await using var host = new StreamHost("Synthetic resize host", encoder, true,
            () => hostIdentity.CreateSignedHostInfo("Synthetic resize host", port), audioCapability: false,
            windowFixture: placement, displayFixture: () => display);
        host.SetHardwareEncoding(false);
        host.SetFitSharedWindows(true);
        int interrupt = 0;
        await using var server = new LanServer(hostIdentity, pairing, async (stream, _, token) =>
        {
            if (Interlocked.Exchange(ref interrupt, 0) == 0)
            {
                await host.RunSessionAsync(stream, token);
                return;
            }
            RequireResize((await Wire.ReadAsync(stream, Wire.MaxClientPayload, token))?.Kind == MessageKind.Hello, "reconnect Hello");
            await Wire.WriteAsync(stream, MessageKind.WindowList, Wire.Encode(Catalog(new(SourceKind.None), [])), token);
            // Let the viewer finish startup before ending the connection cleanly.
            RequireResize((await Wire.ReadAsync(stream, Wire.MaxClientPayload, token))?.Kind == MessageKind.FetchMenu, "viewer ready");
            await Wire.WriteAsync(stream, MessageKind.Goodbye, Wire.Encode(new { message = "Sharing stopped." }), token);
        });
        await server.StartAsync(0, lifetime.Token, loopbackOnly: true);
        port = server.Port;
        host.Start();

        var preferences = new ViewerPreferences(FrameRate: 3, RequestHdr: false, SeamlessHeader: 1,
            Media: new(Codec: "hevc", HardwareDecoding: false, Renderer: 1));
        preferences.Save(Path.Combine(state, "preferences.dpapi"));
        var client = new ViewerClient(viewerIdentity, Path.Combine(state, "hosts.dpapi"), encoder);
        await client.PairAsync("127.0.0.1", port, pairing.OpenPairingWindow(port).Code, lifetime.Token);
        var appearance = new AppPreferencesStore();
        if (ResizeNativeVisualReview) appearance.Update(new(Material: WindowMaterial.Solid));
        appearance.Update(appearance.Current with { ComputerCards = true });
        var viewer = new ViewerWindow(client, false, state, appPreferences: appearance);
        try
        {
            var root = (Grid)viewer.Content;
            root.RequestedTheme = ElementTheme.Dark;
            await RenderAsync(root, 1000, 720, Path.Combine(state, "resize-startup.png"));
            root.Width = root.Height = double.NaN;
            nint handle = WinRT.Interop.WindowNative.GetWindowHandle(viewer);
            int cloak = 1;
            int result = ViewerChromeNative.DwmSetWindowAttribute(handle, 13, ref cloak, sizeof(int));
            if (result < 0) throw new InvalidOperationException($"Could not cloak resize fixture: 0x{result:X8}.");
            int beforeShow = DwmGetWindowAttribute(handle, 14, out int beforeShowState, sizeof(int));
            if (beforeShow < 0 || beforeShowState == 0)
                throw new InvalidOperationException("Resize fixture cloak could not be verified before showing the window.");
            ShowFrameWindow(handle, 4); // SW_SHOWNOACTIVATE
            viewer.AppWindow.Resize(new(1000, 720));
            await UntilAsync(() => DwmGetWindowAttribute(handle, 14, out int cloaked, sizeof(int)) >= 0 && cloaked != 0,
                "cloaked loopback viewer");

            var computers = GetPrivateField<ViewerHostPicker>(viewer, "hostPicker");
            computers.UpdateHosts();
            InvokeComputerAction(computers, 0);
            var sources = GetPrivateField<ComboBox>(viewer, "sources");
            await UntilAsync(() => host.Status.Devices == 1 && sources.Items.Count >= 3 && sources.IsEnabled,
                "real viewer loopback connection and synthetic catalog");
            sources.SelectedIndex = 2;
            await UntilAsync(() => GetPrivateField<int>(viewer, "imageWidth") >= 800,
                "human-sized generated Windows host stream");
            int initialFrameWidth = GetPrivateField<int>(viewer, "imageWidth"), initialFrameHeight = GetPrivateField<int>(viewer, "imageHeight");
            await UntilAsync(() => host.LatestViewport is { Scale: null }, "regular viewport over the wire");
            RequireResize(placement.Bounds == LoopbackWindowPlacement.Original,
                "Regular viewing changed the original simulated host window bounds.");
            await SnapshotAsync("resize-loopback-regular.png");

            viewer.ToggleSeamlessMode();
            await UntilAsync(() => IsSeamless(viewer) && host.LatestViewport is { Scale: 1 } && FitsLatestViewport(),
                "seamless viewport fitting the simulated physical host window");
            viewer.AppWindow.Resize(new(1100, 790));
            await UntilAsync(() => FitsLatestViewport() && host.LatestViewport is { Width: > 1000 },
                "native viewer resize reaching the simulated host window");
            int fittedWidth = placement.CaptureBounds.Width;
            await UntilAsync(() => GetPrivateField<int>(viewer, "imageWidth") == (fittedWidth & ~1),
                "resized host stream decoded by the real viewer");
            var fittedPhysicalBounds = placement.CaptureBounds;
            await SnapshotAsync("resize-loopback-seamless.png");
            viewer.ToggleSeamlessMode();
            await UntilAsync(() => !IsSeamless(viewer) && host.LatestViewport is { Scale: null } &&
                placement.Bounds == LoopbackWindowPlacement.Original, "original physical placement after seamless exit");
            Console.WriteLine("PASS real ViewerWindow TLS connection, generated Windows host stream, native resize fitting and original physical placement after seamless exit.");

            host.ChangeSettings(new(null, null, null, null, null, VirtualDisplay: true));
            viewer.ToggleSeamlessMode();
            await UntilAsync(() => display.Adds == 1 && placement.CaptureBounds.Left == 4096 && FitsLatestViewport(),
                "simulated virtual display staging from the viewer viewport");
            await UntilAsync(() => GetPrivateField<RemoteHostSettings?>(viewer, "currentHostSettings")?.Stream?.OnVirtualDisplay == true,
                "running virtual capture metadata in the real viewer");
            var retainedMode = display.Mode;
            int placements = placement.Placements;
            InvokePrivate(viewer, "OnEnteredMoveSize", null, null);
            foreach (int width in new[] { 1120, 1160, 1200 })
            {
                viewer.AppWindow.Resize(new(width, 820));
                await Task.Delay(100);
                viewer.Content.UpdateLayout();
                InvokePrivate(viewer, "SendPendingViewport");
            }
            await UntilAsync(() => placement.Placements > placements, "live Windows app fit during the resize gesture");
            RequireResize(display.Adds == 1 && display.Mode == retainedMode,
                "Dragging the viewer changed the display mode before the gesture ended.");
            InvokePrivate(viewer, "OnExitedMoveSize", null, null);
            await UntilAsync(() => FitsLatestViewport() && host.LatestViewport is { Width: > 1150 } &&
                placement.Placements > placements, "final virtual host window bounds after native resize");
            RequireResize(display.Adds == 1 && display.Removes == 0 && display.Mode == retainedMode,
                "An ordinary staged window resize replaced the simulated display.");
            var fittedVirtualBounds = placement.CaptureBounds;

            InvokePrivate(viewer, "StopViewing");
            await UntilAsync(() => placement.Bounds == LoopbackWindowPlacement.Original && display.Removes == 0 &&
                !IsSeamless(viewer), "original placement with the connected display retained after stopping the source");
            sources.SelectedIndex = 2;
            await UntilAsync(() => display.Adds == 1 && placement.CaptureBounds.Left == 4096 &&
                GetPrivateField<int>(viewer, "imageWidth") > 0, "second staged synthetic source");
            InvokeButton(GetPrivateField<Button>(viewer, "endSession"));
            await UntilAsync(() => host.Status.Devices == 0 && placement.Bounds == LoopbackWindowPlacement.Original &&
                display.Removes == 1 && GetPrivateField<object?>(viewer, "session") is null,
                "original placement and output removal after viewer disconnect");
            RequireResize(display.RestoredBeforeEveryRemoval,
                "The simulated output was removed before restoring the original host placement.");
            File.WriteAllBytes(Path.Combine(output, "resize-loopback-results.json"), Wire.Encode(new
            {
                capture = "Generated test pattern", topology = "Simulated virtual display backend", dpi = GetFrameDpi(handle),
                initialFrame = new { width = initialFrameWidth, height = initialFrameHeight },
                originalWindow = LoopbackWindowPlacement.Original,
                fittedPhysicalVisibleBounds = fittedPhysicalBounds, fittedVirtualVisibleBounds = fittedVirtualBounds,
                retainedDisplayMode = retainedMode, displayAdds = display.Adds, displayRemoves = display.Removes,
                restoredWindow = placement.Bounds, restoredBeforeEveryRemoval = display.RestoredBeforeEveryRemoval,
                screenshots = new[] { "resize-loopback-regular.png", "resize-loopback-seamless.png" },
                nativeReview = ResizeNativeVisualReview,
                nativeReviewMaterial = ResizeNativeVisualReview ? "Solid full-window captures and default Mica control interiors" : null,
                nativeScreenshots = ResizeNativeVisualReview
                    ? new[] { "resize-loopback-regular-native.png", "resize-loopback-seamless-native.png",
                        "resize-source-native-mica.png", "resize-preview-native-mica.png" } : []
            }));
            Console.WriteLine("PASS end-to-end staged window resize, retained display capacity, source-stop restoration and disconnect restoration before simulated output removal.");
            var problem = GetPrivateField<InfoBar>(viewer, "connectionError");
            var retry = GetPrivateField<Button>(viewer, "connect");
            RequireResize(!problem.IsOpen && GetPrivateField<ViewerHostPicker>(viewer, "hostPicker").Visibility == Visibility.Visible,
                "A local disconnect must return to the computers list.");
            var key = client.PairedDevice("127.0.0.1", port);
            var lastPicture = new ComputerPreviews(state, client.PairedDevices).Find(key);
            RequireResize(lastPicture is { Width: > 0, Height: > 0 } && lastPicture.Bgra.Distinct().Take(4).Count() == 4,
                "The card did not restore a generated picture from the authenticated session.");
            Console.WriteLine("PASS Connect from the computer menu and protected last-session preview.");
            Interlocked.Exchange(ref interrupt, 1);
            viewer.SelectHost(new("127.0.0.1", port, "Synthetic resize host", true));
            await UntilAsync(() => GetPrivateField<object?>(viewer, "session") is null && problem.IsOpen,
                "host-initiated session end");
            RequireResize(problem.Message == "Sharing stopped." && retry is { IsEnabled: true, Content: "Reconnect" },
                $"Expected the host reason and a reconnect action, got '{problem.Message}' and '{retry.Content}'.");
            await SnapshotAsync("session-ended.png");
            InvokeButton(retry);
            await UntilAsync(() => host.Status.Devices == 1 && sources.IsEnabled && sources.Items.Count >= 3 && !problem.IsOpen,
                "reconnect to the paired host without entering a new code");
            InvokeButton(GetPrivateField<Button>(viewer, "endSession"));
            await UntilAsync(() => host.Status.Devices == 0 && GetPrivateField<object?>(viewer, "session") is null,
                "closing the reconnected session");
            Console.WriteLine("PASS host goodbye, reconnect with the saved identity, and intentional disconnect.");
            InvokePrivate(viewer, "RemoveComputer", "127.0.0.1", port);
            RequireResize(!client.IsPaired("127.0.0.1", port) && key is not null &&
                new ComputerPreviews(state, [key]).Find(key) is null, "Forget pairing retained a saved identity or image.");
        }
        finally
        {
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            viewer.Closed += (_, _) => closed.TrySetResult();
            viewer.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(12));
        }

        bool FitsLatestViewport() => host.LatestViewport is { Scale: 1 } viewport &&
            placement.CaptureBounds.Width == (int)Math.Round(viewport.Width) &&
            placement.CaptureBounds.Height == (int)Math.Round(viewport.Height);

        async Task SnapshotAsync(string filename)
        {
            var content = (Grid)viewer.Content;
            int width = (int)Math.Round(content.ActualWidth), height = (int)Math.Round(content.ActualHeight);
            await RenderAsync(content, width, height, Path.Combine(output, filename));
            content.Width = content.Height = double.NaN;
            viewer.Content.UpdateLayout();
            if (ResizeNativeVisualReview)
            {
                await CaptureResizeNativeReviewAsync(viewer, Path.Combine(output, Path.GetFileNameWithoutExtension(filename) + "-native.png"));
                if (filename == "resize-loopback-regular.png")
                {
                    // Compare the default transparent Mica presentation using only
                    // opaque control interiors, keeping wallpaper outside the saved images.
                    appearance.Update(new());
                    await Task.Delay(150);
                    var sourceText = Elements<TextBlock>(GetPrivateField<ComboBox>(viewer, "sources"))
                        .Single(text => text.Text == "Fixture editor: Generated document");
                    var preview = GetPrivateField<StackPanel>(viewer, "previewItems").Children.OfType<Button>().Single();
                    await CaptureResizeNativeReviewAsync(viewer, Path.Combine(output, "resize-source-native-mica.png"), sourceText);
                    await CaptureResizeNativeReviewAsync(viewer, Path.Combine(output, "resize-preview-native-mica.png"), preview, 8);
                    appearance.Update(new(Material: WindowMaterial.Solid));
                }
            }
        }
    }

    private static void RequireResize(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class LoopbackWindowPlacement : ISharedWindowPlatform
    {
        internal static readonly Rectangle Original = new(80, 60, 1280, 800);
        private readonly object gate = new();
        private Rectangle bounds = Original;
        private int placements;
        internal Rectangle Bounds { get { lock (gate) return bounds; } }
        internal Rectangle CaptureBounds { get { lock (gate) return Rectangle.Inflate(bounds, -8, -8); } }
        internal int Placements => Volatile.Read(ref placements);
        public bool Available => true;
        public DesktopWindow? Resolve(uint id)
        {
            lock (gate) return id == 1
                ? new(1, "Generated document", "Fixture editor", "org.example.fixture", bounds, 1, 1)
                    { VisibleBounds = Rectangle.Inflate(bounds, -8, -8) } : null;
        }
        public bool CanResize(nint handle) => handle == 1;
        public uint Dpi(nint handle) => 96;
        public Rectangle WorkArea(nint handle) => new(0, 0, 2560, 1440);
        public bool Place(nint handle, Rectangle value, bool synchronous)
        {
            if (handle != 1) return false;
            lock (gate) bounds = value;
            Interlocked.Increment(ref placements);
            return true;
        }
    }

    private sealed class LoopbackDisplayBackend(LoopbackWindowPlacement placement) : IVirtualDisplayBackend
    {
        private readonly object gate = new();
        private Guid owner;
        private int adds, removes;
        private VirtualDisplayMode? mode;
        internal int Adds => Volatile.Read(ref adds);
        internal int Removes => Volatile.Read(ref removes);
        internal VirtualDisplayMode? Mode { get { lock (gate) return mode; } }
        internal bool RestoredBeforeEveryRemoval { get; private set; } = true;
        public int WatchdogMilliseconds => 100;
        public Task<string> AddAsync(Guid requestedOwner, VirtualDisplayMode requestedMode, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            requestedMode.Validate();
            lock (gate)
            {
                RequireResize(owner == Guid.Empty, "The simulated backend already owns an output.");
                owner = requestedOwner;
                mode = requestedMode;
            }
            Interlocked.Increment(ref adds);
            return Task.FromResult("resize-fixture-output");
        }
        public ValueTask RemoveAsync(Guid requestedOwner)
        {
            lock (gate)
            {
                RequireResize(owner == requestedOwner, "Removal targeted a different simulated output owner.");
                RestoredBeforeEveryRemoval &= placement.Bounds == LoopbackWindowPlacement.Original;
                owner = Guid.Empty;
                mode = null;
            }
            Interlocked.Increment(ref removes);
            return ValueTask.CompletedTask;
        }
        public void Ping() { }
        public void Dispose() { }
    }
}
