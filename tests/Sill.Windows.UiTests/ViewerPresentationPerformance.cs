using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Video;
using Sill.Windows.Viewer;
using Vortice.DXGI;

namespace Sill.Windows.UiTests;

public sealed partial class TestApplication
{
    internal static bool PresentationPerformance { get; set; }

    private static async Task CheckPresentationPerformanceAsync(string state, string ffmpeg)
    {
        Console.WriteLine("Starting opt-in generated presentation benchmark; physical scanout is unmeasured.");
        const int count = 240;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        foreach (int depth in new[] { 10, 8 })
        {
            var start = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string argument in new[] { "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=3840x2160:rate=60",
                "-frames:v", count.ToString(), "-c:v", "libx265", "-preset", "ultrafast", "-tune", "zerolatency", "-pix_fmt",
                depth == 10 ? "yuv420p10le" : "yuv420p", "-x265-params",
                "aud=1:repeat-headers=1:bframes=0:keyint=120:pools=2:frame-threads=1:log-level=error:colorprim=bt709:transfer=bt709:colormatrix=bt709:range=limited",
                "-f", "hevc", "pipe:1" }) start.ArgumentList.Add(argument);
            using var encoder = Process.Start(start)!;
            using var job = new ChildProcessJob(); job.Add(encoder);
            using var output = new MemoryStream();
            var errors = encoder.StandardError.ReadToEndAsync(deadline.Token);
            await encoder.StandardOutput.BaseStream.CopyToAsync(output, deadline.Token);
            await encoder.WaitForExitAsync(deadline.Token);
            if (encoder.ExitCode != 0) throw new IOException(await errors);
            var packets = new List<EncodedVideoFrame>();
            var parser = new HevcAnnexBReader();
            void Emit(byte[] bytes, bool key, byte[]? sets) => packets.Add(new(bytes, key, 0, sets));
            parser.Append(output.ToArray(), Emit); parser.Complete(Emit);
            foreach (bool hardware in depth == 10 ? new[] { true, false } : new[] { true })
                await MeasureAsync(depth, hardware, packets);
        }

        async Task MeasureAsync(int depth, bool hardware, List<EncodedVideoFrame> packets)
        {
            string directory = Path.Combine(state, $"presentation-{depth}-{hardware}"); Directory.CreateDirectory(directory);
            new ViewerPreferences(ControlHost: false, MuteAudio: true, Media: new(BitDepth: depth, HardwareDecoding: hardware))
                .Save(Path.Combine(directory, "preferences.dpapi"));
            using var identity = HostIdentity.CreateEphemeral();
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var viewer = new ViewerWindow(new ViewerClient(identity, Path.Combine(directory, "hosts.dpapi"), ffmpeg), false, directory,
                appPreferences: new(directory));
            var outbound = Channel.CreateUnbounded<WireMessage>();
            SetPrivateField(viewer, "session", lifetime); SetPrivateField(viewer, "outbound", outbound);
            nint foreground = PresentationGetForegroundWindow();
            nint handle = WinRT.Interop.WindowNative.GetWindowHandle(viewer);
            PresentationSetWindowLongPtr(handle, -20, PresentationGetWindowLongPtr(handle, -20) | 0x08000000);
            long lastPresented = 0, lastPresentedAt = 0, firstSteadyAt = 0, steadyPresented = 0, rendering = 0;
            var renderTimes = new List<long>();
            void Observe(object? sender, object args)
            {
                rendering++;
                long presented = GetPrivateField<long>(viewer, "presentedFrames");
                if (presented > lastPresented)
                {
                    lastPresentedAt = Stopwatch.GetTimestamp();
                    if (GetPrivateField<long>(viewer, "decodedFrames") >= 60)
                    {
                        if (firstSteadyAt == 0) { firstSteadyAt = lastPresentedAt; steadyPresented = presented; }
                        renderTimes.Add(lastPresentedAt);
                    }
                    lastPresented = presented;
                }
            }
            try
            {
                viewer.AppWindow.Resize(new(920, 650));
                viewer.AppWindow.Show(false);
                await UntilAsync(() => ((FrameworkElement)viewer.Content).IsLoaded, "nonactivating presentation fixture");
                if (PresentationGetForegroundWindow() != foreground) throw new InvalidOperationException("Nonactivating presentation fixture changed focus.");
                var source = new RemoteWindow(1, "Generated 4K60 video", "Video fixture", Width: 3840, Height: 2160);
                ApplyCatalog(viewer, Catalog(new(SourceKind.Window, source.Id), [source]));
                InvokePrivate(viewer, "BeginHdrSession");
                var receive = (Action<ViewerVideoFrame>)typeof(ViewerWindow).GetMethod("ReceiveVideoFrame", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .CreateDelegate(typeof(Action<ViewerVideoFrame>), viewer);
                InvokePrivate(viewer, "StartViewerRendering");
                CompositionTarget.Rendering += Observe;
                var allDecoded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                int decoded = 0;
                await using var decoder = new ViewerVideoSession(ffmpeg, frame =>
                {
                    receive(frame);
                    if (Interlocked.Increment(ref decoded) == packets.Count) allDecoded.TrySetResult();
                }, () => { }, false, lifetime.Token, hardwareAcceleration: hardware, highPrecisionOutput: depth == 10);
                long started = Stopwatch.GetTimestamp();
                var sending = Task.Run(async () =>
                {
                    for (int i = 0; i < packets.Count; i++)
                    {
                        double wait = i / 60d - Stopwatch.GetElapsedTime(started).TotalSeconds;
                        if (wait > 0) await Task.Delay(TimeSpan.FromSeconds(wait), lifetime.Token);
                        var packet = packets[i];
                        if (packet.ParameterSets is not null && !await decoder.ConfigureAsync(packet.ParameterSets)) throw new InvalidDataException("Generated stream configuration failed.");
                        if (await decoder.WriteAsync((byte[])packet.Payload.Clone(), packet.IsKeyframe, lifetime.Token) != true) throw new InvalidDataException("Generated frame rejected.");
                    }
                }, lifetime.Token);
                await await Task.WhenAny(sending, decoder.Completion).WaitAsync(TimeSpan.FromSeconds(20));
                try { await await Task.WhenAny(allDecoded.Task, decoder.Completion).WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (Exception error) { throw new InvalidOperationException($"Presentation benchmark failed after decoding {decoded}/{packets.Count} frames.", error); }
                await UntilAsync(() => GetPrivateField<ViewerVideoFrame?>(viewer, "latestFrame") is null && !GetPrivateField<bool>(viewer, "presenting"), "last generated frame consumed");
                long presented = GetPrivateField<long>(viewer, "presentedFrames");
                var presenter = GetPrivateField<HdrViewerSurface?>(viewer, "hdrSurface");
                var chain = presenter is null ? null : GetPrivateField<IDXGISwapChain3?>(presenter, "swapChain");
                bool bitmap = GetPrivateField<Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap?>(viewer, "decodedBitmap") is not null && GetPrivateField<SwapChainPanel>(viewer, "hdrPanel").Visibility != Visibility.Visible;
                string accepted = chain is null ? "unavailable" : chain.LastPresentCount.ToString();
                if (renderTimes.Count < 2 || lastPresentedAt <= firstSteadyAt)
                {
                    Console.WriteLine($"SKIP cadence: fewer than two steady presentation callbacks; decodedFrames={decoded}/{packets.Count}; presentedFrames={presented}; RenderingEvents={rendering}; DXGI LastPresentCount={accepted}; actualBitmap={bitmap}. Hidden or occluded compositor timing cannot establish visible cadence.");
                    return;
                }
                double steadyFps = (presented - steadyPresented) / Stopwatch.GetElapsedTime(firstSteadyAt, lastPresentedAt).TotalSeconds;
                double[] intervals = renderTimes.Zip(renderTimes.Skip(1), (a, b) => Stopwatch.GetElapsedTime(a, b).TotalMilliseconds).Order().ToArray();
                double finalDelay = Stopwatch.GetElapsedTime(started + (packets.Count - 1) * Stopwatch.Frequency / 60, lastPresentedAt).TotalMilliseconds;
                if (PresentationGetForegroundWindow() != foreground) throw new InvalidOperationException("Foreground changed during the presentation benchmark; timing is invalid.");
                Console.WriteLine($"PRESENTATION 3840x2160 SDR{depth} 4:2:0 BT709 limited 60fps {packets.Count}frames; decoder={GetPrivateField<string>(viewer, "videoDecodeMode")}; presenter={(chain is not null ? "FP16 scRGB DXGI" : bitmap ? "WinUI bitmap" : "unavailable")}; window=920x650 visible/noactivate; VSync=default0; decodedFrames={GetPrivateField<long>(viewer, "decodedFrames")}; presentedFrames={presented}; inferredUnpresented={decoded - presented}; DXGI LastPresentCount={accepted}; steady={steadyFps:F1}fps; frameInterval p50={intervals[intervals.Length / 2]:F1}ms p95={intervals[(int)(intervals.Length * .95)]:F1}ms; finalScheduledToConsumed={finalDelay:F1}ms; RenderingEvents={rendering}; physicalScanout=unmeasured; foregroundUnchanged={PresentationGetForegroundWindow() == foreground}.");
            }
            finally
            {
                CompositionTarget.Rendering -= Observe; InvokePrivate(viewer, "StopViewerRendering");
                lifetime.Cancel(); outbound.Writer.TryComplete(); SetPrivateField(viewer, "session", null); SetPrivateField(viewer, "outbound", null);
                viewer.Close();
            }
        }
    }

    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")] private static extern nint PresentationGetForegroundWindow();
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint PresentationGetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint PresentationSetWindowLongPtr(nint window, int index, nint value);
}
