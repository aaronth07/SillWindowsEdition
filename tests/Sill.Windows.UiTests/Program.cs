using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Sill.Windows.Host;
using Sill.Windows.Networking;
using Sill.Windows.Viewer;

namespace Sill.Windows.UiTests;

internal static class Program
{
    [STAThread]
    internal static int Main(string[] arguments)
    {
        if (arguments.Length > 0 && arguments[0] == "--internal-capture-worker")
            return Sill.Windows.Video.GdiCaptureWorker.RunAsync(arguments[1..]).GetAwaiter().GetResult();
        bool presentationPerformance = arguments is ["--presentation-performance", "--ffmpeg", _];
        TestApplication.PresentationPerformance = presentationPerformance;
        bool presentationRetries = arguments is ["--presentation-retry-fixtures"];
        TestApplication.PresentationRetries = presentationRetries;
        bool qrHarness = arguments is ["--qr-harness"];
        bool cursorPolicyHarness = arguments is ["--cursor-policy-harness", _, "--ffmpeg", _];
        bool sourceSelectionHarness = arguments is ["--source-selection-harness", _, "--ffmpeg", _];
        bool recordingNoticeHarness = arguments is ["--recording-notice-harness", _];
        bool fileHarness = arguments is ["--file-harness", _];
        bool penHarness = arguments is ["--pen-harness", _];
        TestApplication.PenHarness = penHarness;
        bool resizeLoopbackHarness = arguments is ["--resize-loopback-harness" or "--resize-native-visual-review", _, "--ffmpeg", _];
        TestApplication.ResizeLoopbackHarness = resizeLoopbackHarness;
        TestApplication.ResizeNativeVisualReview = resizeLoopbackHarness && arguments[0] == "--resize-native-visual-review";
        TestApplication.ProductReview = arguments is ["--product-review" or "--focused-review", _];
        TestApplication.FocusedReview = TestApplication.ProductReview && arguments[0] == "--focused-review";
        bool renderOnly = TestApplication.ProductReview || resizeLoopbackHarness || penHarness || fileHarness || recordingNoticeHarness || sourceSelectionHarness || cursorPolicyHarness || arguments is ["--render-ui", _] or ["--render-ui", _, "--ffmpeg", _];
        bool cursorHarness = arguments is ["--cursor-harness" or "--system-cursor-harness" or "--transparent-cursor-harness"];
        bool cornerClipHarness = arguments is ["--corner-clip-harness"];
        bool nativeFrameHarness = arguments is ["--native-frame-harness"];
        bool hdrDisplayHarness = arguments is ["--hdr-display-harness"];
        bool hdrNativeViewer = arguments is ["--hdr-native-viewer", "--ffmpeg", _];
        bool pairDevice = arguments is ["--pair-device", "--ffmpeg", _];
        string? encoder = presentationPerformance ? arguments[2] : arguments is ["--ffmpeg", var interactive] ? interactive :
            hdrNativeViewer ? arguments[2] :
            pairDevice ? arguments[2] :
            arguments is ["--render-ui" or "--source-selection-harness" or "--cursor-policy-harness" or "--resize-loopback-harness" or "--resize-native-visual-review", _, "--ffmpeg", var offscreen] ? offscreen : null;
        if ((!renderOnly && encoder is null && !cursorHarness && !cornerClipHarness && !nativeFrameHarness && !hdrDisplayHarness && !qrHarness && !presentationRetries) || (encoder is not null && !File.Exists(encoder)))
        {
            Console.Error.WriteLine("Use --resize-loopback-harness OUTPUT_DIRECTORY --ffmpeg PATH for a cloaked viewer connected to a generated Windows host with simulated window placement and virtual displays.");
            Console.Error.WriteLine("Use --resize-native-visual-review OUTPUT_DIRECTORY --ffmpeg PATH for the same fixture with brief nonactivating native composition captures of only its viewer window.");
            Console.Error.WriteLine("Use --hdr-native-viewer --ffmpeg PATH for generated-window capture and HDR ViewerWindow presentation on an active HDR output, --hdr-display-harness for hidden HDR display transition checks, --file-harness OUTPUT_DIRECTORY for hidden file controls, --recording-notice-harness OUTPUT_DIRECTORY for hidden host recording notice checks, --render-ui OUTPUT_DIRECTORY for offscreen layout checks, --source-selection-harness OUTPUT_DIRECTORY --ffmpeg PATH for dropdown and launcher checks, --cursor-policy-harness OUTPUT_DIRECTORY --ffmpeg PATH for cursor hover checks, --ffmpeg PATH for interactive tests, --pair-device --ffmpeg PATH for a temporary LAN pairing test, --cursor-harness for viewport cursor checks, --system-cursor-harness or --transparent-cursor-harness for isolated cursor creation, or --corner-clip-harness for synthetic clip rendering, or --native-frame-harness for hidden native frame checks.");
            return 1;
        }
        int exitCode = 1;
        Sill.Windows.WindowsDesktopRuntime.InitializeWindowsAppSdk();
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(initialization =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new TestApplication(renderOnly ? Path.GetFullPath(arguments[1]) : null,
                encoder is null ? "" : Path.GetFullPath(encoder), cursorHarness ? arguments[0] : null, cornerClipHarness, pairDevice, sourceSelectionHarness,
                cursorPolicyHarness, nativeFrameHarness, qrHarness, recordingNoticeHarness, fileHarness, result => exitCode = result, hdrDisplayHarness, hdrNativeViewer);
        });
        return exitCode;
    }
}

public sealed partial class TestApplication : Application
{
    private readonly string ffmpeg;
    private readonly Action<int> result;
    private readonly string? renderDirectory;
    private readonly string? cursorHarness;
    private readonly bool cornerClipHarness;
    private readonly bool pairDevice;
    private readonly bool sourceSelectionHarness;
    private readonly bool cursorPolicyHarness;
    private readonly bool nativeFrameHarness;
    private readonly bool qrHarness;
    private readonly bool recordingNoticeHarness;
    private readonly bool fileHarness;
    private readonly bool hdrDisplayHarness;
    private readonly bool hdrNativeViewer;
    internal TestApplication(string? renderDirectory, string ffmpeg, string? cursorHarness, bool cornerClipHarness, bool pairDevice, bool sourceSelectionHarness,
        bool cursorPolicyHarness, bool nativeFrameHarness, bool qrHarness, bool recordingNoticeHarness, bool fileHarness, Action<int> result, bool hdrDisplayHarness = false, bool hdrNativeViewer = false)
    {
        this.ffmpeg = ffmpeg;
        this.renderDirectory = renderDirectory;
        this.cursorHarness = cursorHarness;
        this.cornerClipHarness = cornerClipHarness;
        this.pairDevice = pairDevice;
        this.sourceSelectionHarness = sourceSelectionHarness;
        this.cursorPolicyHarness = cursorPolicyHarness;
        this.nativeFrameHarness = nativeFrameHarness;
        this.qrHarness = qrHarness;
        this.recordingNoticeHarness = recordingNoticeHarness;
        this.fileHarness = fileHarness;
        this.hdrDisplayHarness = hdrDisplayHarness;
        this.hdrNativeViewer = hdrNativeViewer;
        this.result = result;
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
        UnhandledException += (_, args) => Console.Error.WriteLine(args.Exception);
        InitializeComponent();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var directory = Directory.CreateTempSubdirectory("sill-control-test-");
        try
        {
            AppAppearance.ConfigureAccentResources(Resources);
            if (ProductReview)
                await ReviewProductAsync(renderDirectory!, directory.FullName);
            else if (ResizeLoopbackHarness)
                await CheckResizeLoopbackAsync(renderDirectory!, directory.FullName, ffmpeg);
            else if (PenHarness)
                await CheckViewerPenAsync(renderDirectory!, directory.FullName);
            else if (PresentationPerformance)
                await CheckPresentationPerformanceAsync(directory.FullName, ffmpeg);
            else if (PresentationRetries)
                await CheckPresentationRetriesAsync(directory.FullName);
            else if (hdrNativeViewer)
            {
                await CheckNativeHdrViewerAsync(directory.CreateSubdirectory("automatic").FullName, ffmpeg, automatic: true);
                await CheckNativeHdrViewerAsync(directory.CreateSubdirectory("software").FullName, ffmpeg, automatic: false);
            }
            else if (hdrDisplayHarness)
                await CheckHdrDisplayMoveAsync(directory.FullName);
            else if (fileHarness)
                await CheckViewerFilesAsync(renderDirectory!, directory.FullName);
            else if (recordingNoticeHarness)
                await CheckRecordingNoticeAsync(renderDirectory!);
            else if (qrHarness)
                await CheckPairingQrPatternsAsync(directory.FullName);
            else if (nativeFrameHarness)
                await CheckNativeFrameAsync(directory.FullName);
            else if (cursorPolicyHarness)
                await CheckCursorPolicyAsync(renderDirectory!, directory.FullName, ffmpeg);
            else if (sourceSelectionHarness)
                await CheckSourceSelectionAsync(renderDirectory!, directory.FullName, ffmpeg);
            else if (pairDevice)
                await PairDeviceAsync();
            else if (cursorHarness == "--system-cursor-harness")
            {
                using var cursor = Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.Arrow);
                Console.WriteLine("PASS platform system arrow cursor creation.");
            }
            else if (cursorHarness == "--transparent-cursor-harness")
            {
                using var cursor = HiddenCursorFactory.CreateTransparent();
                Console.WriteLine("PASS custom transparent HCURSOR conversion.");
            }
            else if (cursorHarness is not null)
                CheckCursorHarness();
            else if (cornerClipHarness)
                await CheckCornerClipHarnessAsync();
            else if (renderDirectory is not null)
            {
                await CheckOversizedPreferencesStartupAsync(directory.FullName);
                await CheckHomeHostActionsAsync(directory.FullName, renderDirectory);
                await CheckRecordingNoticeAsync(renderDirectory);
                await RenderViewerAsync(renderDirectory, directory.FullName);
                if (ffmpeg.Length > 0)
                    await RenderConnectedAsync(renderDirectory, directory.FullName, ffmpeg);
            }
            else
            {
                await CheckViewerAsync(directory.FullName);
                Console.WriteLine("PASS native viewer controls, pairing, live picture, display modes, privacy and preferences");
            }
            result(0);
        }
        catch (Exception error) { Console.Error.WriteLine(error); }
        finally { directory.Delete(true); Exit(); }
    }

    // Explicit live review on the LAN with ephemeral keys and a generated video source.
    private async Task PairDeviceAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        using var identity = HostIdentity.CreateEphemeral();
        const string name = "Sill pairing test";
        using var pairing = new PairingManager(identity, null, name);
        int port = 0;
        await using var host = new StreamHost(name, ffmpeg, true, () => identity.CreateSignedHostInfo(name, port));
        await using var server = new LanServer(identity, pairing, (stream, _, ct) => host.RunSessionAsync(stream, ct));
        await server.StartAsync(0, timeout.Token);
        port = server.Port;
        await using var discovery = new MdnsAdvertiser(name, port, identity.CreateRecognitionTag());
        await discovery.StartAsync(timeout.Token);
        host.Start();
        var window = new HostWindow(host, pairing, port, true, discovery, () => { }, 0, () => (true, null));
        try
        {
            window.ShowSettings(true);
            Console.WriteLine("Live test ready. Scan the pairing code in the host settings window.");
            while (host.State.Stream is null && window.AppWindow.IsVisible)
                await Task.Delay(200, timeout.Token);
            if (host.State.Stream is null) throw new InvalidOperationException("Device review closed before a source was selected.");
            Console.WriteLine("PASS external device paired, opened an authenticated session and selected the test source.");
            await Task.Delay(TimeSpan.FromSeconds(45));
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException(pairing.PairedDevices.Count == 0
                ? "The device test expired before pairing completed."
                : "The device paired, but did not select a source before the test expired.");
        }
        finally { window.PrepareToQuit(); window.Close(); }
    }

    private static void CheckCursorHarness()
    {
        var viewport = new RemoteViewport();
        try
        {
            if (!viewport.HasTransparentCursor) throw new InvalidOperationException("The transparent WinUI input cursor could not be created.");
            if (viewport.UsesTransparentCursor) throw new InvalidOperationException("The remote cursor was hidden before it became active.");
            viewport.SetRemoteCursorVisible(true);
            if (!viewport.UsesTransparentCursor) throw new InvalidOperationException("The transparent WinUI input cursor was not applied.");
            viewport.SetRemoteCursorVisible(false);
            if (viewport.UsesTransparentCursor) throw new InvalidOperationException("The local cursor was not restored after the remote cursor left.");
            Console.WriteLine("PASS app-local transparent cursor creation, activation and restoration.");
        }
        finally { viewport.DisposeCursor(); }
    }

    private async Task CheckViewerAsync(string directory)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var identity = HostIdentity.CreateEphemeral();
        using var viewerIdentity = HostIdentity.CreateEphemeral();
        using var pairing = new PairingManager(identity, null, "Test host");
        int port = 0;
        await using var host = new StreamHost("Test host", ffmpeg, true, () => identity.CreateSignedHostInfo("Test host", port));
        await using var server = new LanServer(identity, pairing, (stream, _, ct) => host.RunSessionAsync(stream, ct));
        await server.StartAsync(0, deadline.Token, loopbackOnly: true);
        port = server.Port;
        host.Start();
        var viewer = new ViewerWindow(new ViewerClient(viewerIdentity, Path.Combine(directory, "hosts.dpapi"), ffmpeg), false, directory);
        // Keep the application dispatcher running while the viewer finishes its asynchronous close.
        var owner = new Window();
        try
        {
            viewer.Activate();
            var root = (FrameworkElement)viewer.Content;
            await UntilAsync(() => Elements<Button>(root).Any(button => Equals(button.Content, "Connect manually")), "computer discovery landing");
            Invoke(Button(root, "Connect manually"));
            await UntilAsync(() => Elements<TextBox>(root).Any(box => Equals(box.Header, "Host address")), "manual connection controls");
            Elements<TextBox>(root).Single(box => Equals(box.Header, "Host address")).Text = "127.0.0.1";
            Elements<Expander>(root).Single(group => Equals(group.Header, "Connection options")).IsExpanded = true;
            await UntilAsync(() => Elements<NumberBox>(root).Any(), "manual port options");
            Elements<NumberBox>(root).Single().Value = port;
            Elements<PasswordBox>(root).Single().Password = pairing.OpenPairingWindow(port).Code;
            Invoke(Button(root, "Connect"));
            await UntilAsync(() => host.Status.Devices == 1 && Source(root)?.IsEnabled == true, "paired session and catalog");
            Source(root)!.SelectedIndex = 2;
            var caption = Elements<TitleBar>(root).Single();
            if (caption.RightHeader is not null) throw new InvalidOperationException("Viewer commands must stay outside the system caption.");
            await UntilAsync(() => Elements<Image>(root).Any(image => image.Source is WriteableBitmap { PixelWidth: 640 }), "decoded window picture");
            Invoke(Button(root, "Seamless app"));
            await UntilAsync(() => viewer.Title.Contains("Test pattern", StringComparison.OrdinalIgnoreCase), "seamless document caption");
            await CheckSeamlessFocusAsync(viewer);
            viewer.AppWindow.Resize(new global::Windows.Graphics.SizeInt32(823, 573));
            Invoke(Button(await OpenToolsAsync(root), "Return to viewer"));
            await UntilAsync(() => viewer.Title == "Sill Viewer for Windows", "restore normal viewer title");
            Invoke(Button(root, "Full screen"));
            await UntilAsync(() => viewer.AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen, "full screen");
            Invoke(Button(root, "Exit full screen"));
            await UntilAsync(() => viewer.AppWindow.Presenter.Kind == AppWindowPresenterKind.Overlapped, "restore full screen");
            Invoke(Button(root, "Picture in picture"));
            await UntilAsync(() => viewer.AppWindow.Presenter.Kind == AppWindowPresenterKind.CompactOverlay, "picture in picture");
            Invoke(Button(root, "Return to viewer"));
            await UntilAsync(() => viewer.AppWindow.Presenter.Kind == AppWindowPresenterKind.Overlapped, "restore compact viewer");
            var viewerSettingsButton = GetPrivateField<Button>(viewer, "toolsButton");
            var viewerSettings = await OpenFlyoutAsync(viewerSettingsButton);
            Elements<Expander>(viewerSettings).Single(section => Equals(section.Header, "Picture")).IsExpanded = true;
            await UntilAsync(() => Elements<RadioButtons>(viewerSettings).Any(box => Equals(box.Header, "Picture size")), "picture settings");
            var mode = Elements<RadioButtons>(viewerSettings).Single(box => Equals(box.Header, "Picture size"));
            mode.SelectedIndex = 1;
            var preference = ViewerPreferences.Load(Path.Combine(directory, "preferences.dpapi"));
            if (preference.PictureSize != 1) throw new InvalidOperationException("Picture size was not saved.");
            viewerSettingsButton.Flyout.Hide();
            Invoke(Button(root, "Picture in picture"));
            await UntilAsync(() => viewer.AppWindow.Presenter.Kind == AppWindowPresenterKind.CompactOverlay, "second compact session");
            host.SetPairingVisible(true);
            await UntilAsync(() => viewer.AppWindow.Presenter.Kind == AppWindowPresenterKind.Overlapped &&
                Source(root)?.IsEnabled == false && !Elements<Image>(root).Any(image => image.Source is WriteableBitmap { PixelWidth: 640 }), "privacy pause clears compact picture");
            host.SetPairingVisible(false);
            await UntilAsync(() => Source(root)?.IsEnabled == true && Elements<Image>(root).Any(image => image.Source is WriteableBitmap { PixelWidth: 640 }), "picture resumes");
        }
        finally
        {
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            viewer.Closed += (_, _) => closed.TrySetResult();
            viewer.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(8));
            owner.Close();
        }
    }

    private static async Task<FrameworkElement> OpenToolsAsync(FrameworkElement root)
    {
        var buttons = Elements<Button>(root).ToArray();
        var anchor = buttons.First(control => control.Visibility == Visibility.Visible
            && control.Parent is UIElement { Visibility: Visibility.Visible }
            && ButtonLabel(control) is "Viewer settings" or "Streaming controls");
        if (anchor.Flyout is Flyout) return await OpenFlyoutAsync(anchor);
        // The streaming icon opens its flyout on click so dragging the icon can move the viewer.
        var tools = buttons.First(control => ButtonLabel(control) == "Viewer settings");
        var flyout = (Flyout)tools.Flyout;
        Invoke(anchor);
        await UntilAsync(() => flyout.IsOpen && ((FrameworkElement)flyout.Content).IsLoaded, "streaming controls flyout");
        return (FrameworkElement)flyout.Content;
    }

    private static async Task<FrameworkElement> OpenFlyoutAsync(Button button)
    {
        var flyout = (Flyout)button.Flyout;
        if (!flyout.IsOpen) flyout.ShowAt(button);
        var content = (FrameworkElement)flyout.Content;
        await UntilAsync(() => content.IsLoaded, "viewer controls flyout");
        return content;
    }

    private static ComboBox? Source(FrameworkElement root) => Elements<ComboBox>(root).FirstOrDefault(box => AutomationProperties.GetName(box) == "Stream source");
    private static Button Button(FrameworkElement root, string text) => Elements<Button>(root).First(button => ButtonLabel(button) == text);
    private static string ButtonLabel(Button button) => AutomationProperties.GetName(button) is { Length: > 0 } name
        ? name : button.Content as string ?? "";
    private static void Invoke(Button button)
    {
        if (!button.IsEnabled) throw new InvalidOperationException($"Disabled button: {ButtonLabel(button)}");
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    }

    private static IEnumerable<T> Elements<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T match) yield return match;
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
            foreach (var child in Elements<T>(VisualTreeHelper.GetChild(parent, i))) yield return child;
    }

    private static async Task UntilAsync(Func<bool> condition, string description)
    {
        long end = Environment.TickCount64 + 12_000;
        while (!condition())
        {
            if (Environment.TickCount64 >= end) throw new TimeoutException($"Timed out waiting for {description}.");
            await Task.Delay(50);
        }
    }
}
