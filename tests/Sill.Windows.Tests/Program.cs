using Sill.Windows.Video;

namespace Sill.Windows.Tests;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--virtual-display-window") return VirtualDisplayFixture.RunWindow(args[1..]);
        if (args is ["--window-capture-bounds-window"]) return WindowCaptureBoundsTests.RunWindow();
        if (args is ["--shared-window-placement-window"]) return SharedWindowPlacementTests.RunWindow();
        if (args is ["--internal-menu-worker"]) return Sill.Windows.Desktop.AccessibleMenuWorker.Run();
        if (args is ["--remote-access-tests"]) { RemoteAccessTests.RunAsync().GetAwaiter().GetResult(); return 0; }
        if (args is ["--menu-fixture-tests"]) { AccessibleMenuTests.RunAsync().GetAwaiter().GetResult(); return 0; }
        if (args is ["--app-catalog-summary"]) { DesktopTests.CheckCatalogSummary(); return 0; }
        if (args is ["--test-sdr-graphics-capture", var handle, var owner])
        {
            GraphicsCaptureWorker.RunAsync(new(CaptureTargetKind.Window,
                (nint)long.Parse(handle, System.Globalization.CultureInfo.InvariantCulture),
                uint.Parse(owner, System.Globalization.CultureInfo.InvariantCulture)),
                new(128, 72, 15, 500_000)).GetAwaiter().GetResult();
            return 0;
        }
        if (args.Length > 0 && args[0] == "--internal-capture-worker")
            return GdiCaptureWorker.RunAsync(args[1..]).GetAwaiter().GetResult();
        try
        {
            if (args is ["--computer-preview-fixtures"])
            {
                ComputerPreviewTests.Run();
                return 0;
            }
            if (args is ["--ffmpeg", var latencyTool, "--viewer-latency"])
            {
                ViewerLatencyTests.RunAsync(Path.GetFullPath(latencyTool)).GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--open-host-fixtures"])
            {
                OpenHostTests.RunAsync().GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--pairing-fixtures"])
            {
                NetworkingTests.RunAsync().GetAwaiter().GetResult();
                ViewerPreferenceTests.Run();
                return 0;
            }
            if (args is ["--viewer-pairing-fixtures"])
            {
                ViewerPairingTests.RunAsync().GetAwaiter().GetResult();
                ViewerPreferenceTests.Run();
                return 0;
            }
            if (args is ["--shared-window-placement-fixtures"])
            {
                SharedWindowPlacementTests.Run();
                return 0;
            }
            if (args is ["--recording-fixtures"])
            {
                CheckRecordingsAsync().GetAwaiter().GetResult();
                return 0;
            }
            if ((args is ["--ffmpeg", _, _] or ["--ffmpeg", _, "--ffprobe", _, _]) &&
                args[^1] is "--recording-formats" or "--recording-loopback" or "--recording-transitions" or "--recording-performance")
            {
                string encoderPath = Path.GetFullPath(args[1]);
                string? probePath = args.Length == 5 ? Path.GetFullPath(args[3]) : null;
                var test = args[^1] switch
                {
                    "--recording-formats" => RecordingMovieWriterTests.RunFfmpegAsync(encoderPath, probePath),
                    "--recording-performance" => RecordingMovieWriterTests.RunPerformanceAsync(encoderPath, probePath),
                    "--recording-transitions" => RecordingTransitionsTests.RunAsync(encoderPath, probePath),
                    _ => RecordingLoopbackTests.RunAsync(encoderPath, probePath)
                };
                test.GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--window-capture-bounds-fixtures"])
            {
                WindowCaptureBoundsTests.Run();
                return 0;
            }
            if (args is ["--ffmpeg", var captureFfmpeg, "--window-capture-bounds-fixtures"])
            {
                WindowCaptureBoundsTests.Run(Path.GetFullPath(captureFfmpeg));
                return 0;
            }
            if (args is ["--pen-fixtures"])
            {
                CheckPenAsync().GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--mac-compatibility-fixtures"])
            {
                MacCompatibilityTests.RunAsync().GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--display-readback"])
            {
                DisplayServiceTests.CheckReadback();
                return 0;
            }
            if (args is ["--display-setup", "install" or "remove"])
            {
                var action = args[1] == "install" ? Host.DisplayAction.Install : Host.DisplayAction.Remove;
                if (Host.DisplaySetup.Installed() == (action == Host.DisplayAction.Install))
                    throw new InvalidOperationException("Display setup is already in the requested state.");
                Host.DisplaySetup.RunAsync(action, CancellationToken.None).GetAwaiter().GetResult();
                Console.WriteLine($"PASS display setup {args[1]}");
                return 0;
            }
            if (args is ["--display-package", var package])
            {
                DisplayServiceTests.VerifyPackage(Path.GetFullPath(package));
                return 0;
            }
            if (args is ["--resize-fixtures"])
            {
                ViewerSeamlessTests.Run();
                VirtualDesktopTests.RunAsync().GetAwaiter().GetResult();
                HostResizeTests.RunAsync().GetAwaiter().GetResult();
                Console.WriteLine("PASS viewer sizing and simulated host display changes, supersession and restoration.");
                return 0;
            }
            if (args is ["--file-viewer-fixtures"])
            {
                FileViewerTests.RunAsync().GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--ffmpeg", var fileVideoFfmpeg, "--file-viewer-fixtures"])
            {
                FileViewerTests.RunAsync(Path.GetFullPath(fileVideoFfmpeg)).GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--file-sender-fixtures"])
            {
                FileTransferSenderTests.RunAsync().GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--video-capability-fixtures"])
            {
                VideoCapabilityTests.RunAsync().GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--ffmpeg", var capabilityFfmpeg, "--video-capability-fixtures"])
            {
                VideoCapabilityTests.RunFfmpegAsync(Path.GetFullPath(capabilityFfmpeg)).GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--virtual-display-fixture"])
            {
                VirtualDisplayFixture.RunAsync().GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--display-session", "separate" or "adjacent"])
            {
                VirtualDisplayFixture.RunSessionAsync(args[1] == "separate").GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--ffmpeg", var loopbackFfmpeg, "--hdr-loopback"])
            {
                HdrLoopbackTests.RunAsync(Path.GetFullPath(loopbackFfmpeg)).GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--ffmpeg", var nativeGradientFfmpeg, "--hdr-native-gradient"])
            {
                HdrLoopbackTests.RunNativeGradientAsync(Path.GetFullPath(nativeGradientFfmpeg)).GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--ffmpeg", var formatFfmpeg, "--video-formats"])
            {
                VideoTests.Run();
                VideoNegotiationTests.RunAsync(Path.GetFullPath(formatFfmpeg)).GetAwaiter().GetResult();
                VideoFormatTests.RunFfmpegAsync(Path.GetFullPath(formatFfmpeg)).GetAwaiter().GetResult();
                ViewerHdrTests.Run();
                ViewerHdrTests.RunFfmpegAsync(Path.GetFullPath(formatFfmpeg)).GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--ffmpeg", var ffmpeg, "--hdr-capture"])
            {
                HostHdrTests.Run();
                HostHdrTests.RunFfmpegAsync(Path.GetFullPath(ffmpeg)).GetAwaiter().GetResult();
                HostHdrTests.RunNativeAsync(Path.GetFullPath(ffmpeg)).GetAwaiter().GetResult();
                return 0;
            }
            RunAsync(args).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static async Task CheckRecordingsAsync()
    {
        RecordingAudioTests.Run();
        await RecordingSessionTests.RunAsync();
    }

    private static async Task CheckPenAsync()
    {
        await PenMessageTests.RunAsync();
        await CursorKindTests.RunAsync();
        RemotePenTests.Run();
        RemotePointerTests.Run();
        HostSettingsTests.PointerPersistence();
        ViewerPenTests.Run();
        await HostPenTests.RunAsync();
    }

    private static async Task RunAsync(string[] args)
    {
        if (args.SequenceEqual(["--file-receiver-fixtures"]))
        {
            await FileReceiverTests.RunAsync();
            return;
        }
        if (args.SequenceEqual(["--file-host-fixtures"]))
        {
            await FileHostTests.RunAsync();
            return;
        }
        if (args.SequenceEqual(["--clipboard-privacy"]))
        {
            await ClipboardImagePrivacyTests.RunAsync();
            return;
        }
        if (args.SequenceEqual(["--clipboard-images"]))
        {
            HostViewerTests.RunProtocolChecks();
            await HostViewerTests.RunClipboardChecksAsync();
            await ClipboardImageTests.RunAsync();
            await ClipboardImagePrivacyTests.RunAsync();
            return;
        }
        if (args.SequenceEqual(["--audio-fixtures"]))
        {
            AudioPlaybackTests.Run();
            AudioPcmLayoutTests.Run();
            await HostAudioTests.RunAsync();
            Console.WriteLine("PASS isolated audio negotiation, channel layouts, privacy, and endpoint safeguards");
            return;
        }
        if (args.SequenceEqual(["--catalog-fixture"]))
        {
            await DesktopImageTests.CheckStreamPreviewsAsync();
            await DesktopImageTests.RunNativeAsync();
            return;
        }
        bool native = args.Contains("--native");
        bool discovery = args.Contains("--discovery");
        bool download = args.Contains("--download-ffmpeg");
        int position = Array.IndexOf(args, "--ffmpeg");
        if (position == args.Length - 1 && position >= 0 ||
            args.Where((_, index) => position < 0 || (index != position && index != position + 1))
                .Any(arg => arg is not ("--native" or "--discovery" or "--download-ffmpeg" or "--video-performance")))
            throw new ArgumentException("Usage: Sill.Windows.Tests [--ffmpeg PATH] [--native] [--discovery] [--download-ffmpeg] [--video-performance].");
        if (native && position < 0)
            throw new ArgumentException("Native capture tests require --ffmpeg PATH.");

        if (native) await DesktopImageTests.RunNativeAsync();

        if (args.Contains("--video-performance"))
        {
            if (position < 0) throw new ArgumentException("Video performance tests require --ffmpeg PATH.");
            await ViewerDecoderPerformanceTests.RunAsync(Path.GetFullPath(args[position + 1]), benchmark: true);
            return;
        }

        await ProtocolTests.RunAsync();
        await ViewerLatencyTests.CheckQueueAsync(CancellationToken.None);
        await CheckPenAsync();
        await CheckRecordingsAsync();
        await MacCompatibilityTests.RunAsync();
        await VirtualDesktopTests.RunAsync();
        await HostResizeTests.RunAsync();
        Console.WriteLine("PASS virtual display protocol, final desktop stop, ownership, resolution changes and cleanup using an isolated backend");
        Console.WriteLine("PASS wire framing, protocol payloads, limits, and video backpressure");
        await AppInstanceTests.RunAsync();
        StartupRegistrationTests.Run();
        AppPreferencesTests.Run();
        ComputerPreviewTests.Run();
        Console.WriteLine("PASS single-instance activation, malformed requests, and isolated settings");
        await HostSettingsTests.RunAsync();
        Console.WriteLine("PASS host preferences, capability limits, and shared settings synchronization");
        MediaToolsTests.Run();
        await MediaToolsTests.RunAcquisitionAsync(download);
        if (download) Console.WriteLine("PASS fresh FFmpeg download and verification");
        Console.WriteLine("PASS FFmpeg locator and saved selection");
        DesktopTests.Run();
        await DesktopImageTests.CheckStreamPreviewsAsync();
        AudioPlaybackTests.Run();
        AudioPcmLayoutTests.Run();
        await HostAudioTests.RunAsync(native);
        Console.WriteLine("PASS isolated AAC-ELD/PCM negotiation, channel layout fixtures, audio privacy, and endpoint safeguards");
        Console.WriteLine("PASS desktop input with an isolated input sink");
        await NetworkingTests.RunAsync();
        Console.WriteLine("PASS pairing, identity storage, DNS-SD, and TLS");
        if (discovery)
        {
            if (await NetworkingTests.RunDiscoveryAsync()) Console.WriteLine("PASS live multicast DNS-SD");
        }
        else Console.WriteLine("SKIP live multicast discovery. Supply --discovery.");
        HostViewerTests.RunProtocolChecks();
        await HostViewerTests.RunClipboardChecksAsync();
        Console.WriteLine("PASS paired-host clipboard preferences, ordered copy and paste, and opt-out");
        ViewerPreferenceTests.Run();
        ViewerSeamlessTests.Run();
        await ViewerResizeTests.FramingAsync();
        Console.WriteLine("PASS viewer controls, pointer coordinates and saved preferences");
        VideoTests.Run();
        Console.WriteLine("PASS HEVC parsing and video profile validation");
        ViewerHdrTests.Run();
        Console.WriteLine("PASS HDR capability, HEVC color metadata, picture layout, and shader compilation");
        Direct2DScalerTests.Run();
        Console.WriteLine("PASS Direct2D scale modes, interpolation differences, and FP16 range preservation");
        if (position >= 0)
        {
            string ffmpeg = Path.GetFullPath(args[position + 1]);
            await VideoTests.RunFfmpegAsync(ffmpeg);
            Console.WriteLine("PASS FFmpeg synthetic encode, restart, decode, and cleanup");
            await ViewerDecoderPerformanceTests.RunAsync(ffmpeg, args.Contains("--video-performance"));
            Console.WriteLine("PASS open-pipe single-frame SDR/HDR playback and automatic/software decoding");
            await ViewerResizeTests.ChangingFormatAsync(ffmpeg);
            Console.WriteLine("PASS landscape, portrait and high-resolution changes in one viewer session");
            await ViewerHdrTests.RunFfmpegAsync(ffmpeg);
            Console.WriteLine("PASS Main 10 P010 decoding, SDR/HDR format changes, and malformed-frame recovery");
            await HostViewerTests.RunAsync(ffmpeg);
            await HostResizeTests.VirtualDesktopVideoAsync(ffmpeg);
            Console.WriteLine("PASS pinned viewer-to-host pairing, catalog, source selection, and decoded frames");
            if (native)
            {
                var displays = new Sill.Windows.Desktop.DesktopCatalog().Displays();
                ProtocolTests.Check(displays.Count > 0 && displays[0].Primary &&
                    displays.All(display => display.Handle != 0 && display.Bounds.Width > 0 && display.Bounds.Height > 0),
                    "native monitor enumeration reports the primary display first");
                await VideoTests.RunNativeAsync(ffmpeg);
                Console.WriteLine("PASS native window, occlusion, monitor, and process cleanup");
            }
        }
        else Console.WriteLine("SKIP FFmpeg and host-viewer integration. Supply --ffmpeg PATH.");
        if (!native) Console.WriteLine("SKIP interactive desktop capture. Supply --ffmpeg PATH --native.");
    }
}
