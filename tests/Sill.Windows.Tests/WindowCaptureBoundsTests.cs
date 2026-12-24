using System.Drawing;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Sill.Windows.Desktop;
using Sill.Windows.Video;
using Sill.Windows.Protocol;

namespace Sill.Windows.Tests;

internal static class WindowCaptureBoundsTests
{
    internal static void Run(string? ffmpeg = null)
    {
        static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException("Window capture bounds: " + message); }
        var negative = new Rectangle(-1000, -500, 641, 481);
        Check(WindowCaptureBounds.Validate(negative, -993, -500, -366, -26) == new Rectangle(-993, -500, 627, 474), "negative coordinates and odd size");
        Check(WindowCaptureBounds.Validate(negative, -1001, -500, -366, -26) == negative, "out-of-bounds frame falls back");
        Check(WindowCaptureBounds.Validate(negative, -900, -400, -900, -300) == negative, "empty frame falls back");
        var maximized = new Rectangle(-1928, -8, 1936, 1056);
        Check(WindowCaptureBounds.Validate(maximized, -1920, 0, 0, 1040) == new Rectangle(-1920, 0, 1920, 1040), "maximized frame within outer bounds");
        Check(WindowCaptureBounds.Validate(maximized, -1930, -10, 1, 1049) == maximized, "invalid maximized frame falls back");
        Check(WindowCaptureBounds.GetVisibleBounds(0, negative) == negative, "invalid handle falls back");
        if (!DesktopSession.IsAvailable)
        {
            Console.WriteLine("SKIP native capture and placement because no interactive desktop is available. Rectangle checks passed.");
            return;
        }
        if (!GraphicsCaptureWorker.IsSupported)
            Console.WriteLine("SKIP Windows Graphics Capture size checks because the capture API is unavailable.");
        nint foreground = GetForegroundWindow();
        using var window = new Fixture { Bounds = new Rectangle(80, 80, 641, 481) };
        window.Show();
        Application.DoEvents();
        window.Refresh();
        Check(GetForegroundWindow() == foreground, "fixture does not activate");
        Check(Native.GetWindowRect(window.Handle, out var rect), "outer rectangle available");
        var outer = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
        var visible = WindowCaptureBounds.GetVisibleBounds(window.Handle, outer);
        if (GraphicsCaptureWorker.IsSupported)
        {
            var item = GraphicsCaptureWorker.CreateItem(new(CaptureTargetKind.Window, window.Handle));
            Check(item.Size.Width == visible.Width && item.Size.Height == visible.Height, "WGC item size equals visible frame");
        }
        var profile = new VideoProfile(313, 241, 15, 500_000);
        using var capture = new GdiCaptureWorker.GdiCapture(new(CaptureTargetKind.Window, window.Handle, (uint)Environment.ProcessId), profile);
        capture.Capture();
        var point = window.PointToScreen(new Point(22, 80));
        int x = (int)((point.X - visible.Left) * (double)profile.Width / visible.Width);
        int y = (int)((point.Y - visible.Top) * (double)profile.Height / visible.Height);
        int index = (y * profile.Width + x) * 4;
        Check(capture.Pixels[index + 2] > 200 && capture.Pixels[index + 1] < 60 && capture.Pixels[index] < 60, "PrintWindow crop matches visible coordinates at odd output size");
        Check(GetForegroundWindow() == foreground, "capture does not activate fixture");
        window.Close();
        using var frameless = new Fixture { FormBorderStyle = FormBorderStyle.None, Bounds = new Rectangle(80, 80, 321, 241) };
        frameless.Show();
        Application.DoEvents();
        Check(Native.GetWindowRect(frameless.Handle, out rect), "frameless outer rectangle available");
        outer = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
        visible = WindowCaptureBounds.GetVisibleBounds(frameless.Handle, outer);
        Check(visible == outer, "frameless window uses full outer bounds");
        if (GraphicsCaptureWorker.IsSupported)
        {
            var item = GraphicsCaptureWorker.CreateItem(new(CaptureTargetKind.Window, frameless.Handle));
            Check(item.Size.Width == visible.Width && item.Size.Height == visible.Height, "frameless WGC size");
        }
        Check(GetForegroundWindow() == foreground, "frameless fixture does not activate");
        frameless.Close();
        ResizeFixture(foreground, ffmpeg);
        Console.WriteLine("PASS nonactivating window capture, fallback crop, visible-frame sizing and placement restoration.");
    }

    internal static int RunWindow()
    {
        using var window = new Fixture { ShowInTaskbar = true, Bounds = new Rectangle(80, 80, 641, 481) };
        window.Shown += (_, _) => { Console.WriteLine((long)window.Handle); Console.Out.Flush(); };
        Application.Run(window);
        return 0;
    }

    private static void ResizeFixture(nint foreground, string? ffmpeg)
    {
        static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException("Window resize fixture: " + message); }
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Missing test executable.");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(System.Reflection.Assembly.GetEntryAssembly()!.Location);
        start.ArgumentList.Add("--window-capture-bounds-window");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Fixture could not start.");
        try
        {
            var ready = process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            Check(long.TryParse(ready, NumberStyles.Integer, CultureInfo.InvariantCulture, out var raw), "owned window reported its handle");
            var handle = (nint)raw;
            var catalog = new DesktopCatalog();
            DesktopWindow? target = null;
            Wait(() => (target = catalog.RefreshWindows().SingleOrDefault(w => w.Handle == handle && w.ProcessId == process.Id)) is not null);
            var original = target!.Bounds;
            var dpi = GetDpiForWindow(handle);
            Check(dpi != 0, "DPI available");
            var sizing = new SharedWindowSize(catalog);
            try
            {
                sizing.Apply(target.Id, new Viewport(400, 300, dpi / 96d, 60));
                Wait(() => catalog.ResolveWindow(target.Id) is { } current && current.CaptureBounds.Size == new Size(400, 300));
                var resized = catalog.ResolveWindow(target.Id)!;
                if (GraphicsCaptureWorker.IsSupported)
                {
                    var item = GraphicsCaptureWorker.CreateItem(new(CaptureTargetKind.Window, handle, (uint)process.Id));
                    Check(item.Size.Width == 400 && item.Size.Height == 300, "WGC size follows requested visible frame");
                }
                var profile = new VideoProfile(313, 241, 15, 500_000);
                using var capture = new GdiCaptureWorker.GdiCapture(new(CaptureTargetKind.Window, handle, (uint)process.Id), profile);
                capture.Capture();
                var point = new Native.POINT { X = 22, Y = 80 };
                Check(ClientToScreen(handle, ref point), "fixture marker location");
                var visible = resized.CaptureBounds;
                int x = (int)((point.X - visible.Left) * (double)profile.Width / visible.Width);
                int y = (int)((point.Y - visible.Top) * (double)profile.Height / visible.Height);
                int index = (y * profile.Width + x) * 4;
                Check(capture.Pixels[index + 2] > 200 && capture.Pixels[index + 1] < 60 && capture.Pixels[index] < 60,
                    "fallback crop tracks resized visible frame");
                if (ffmpeg is not null)
                {
                    var videoProfile = new VideoProfile(320, 240, 15, 8_000_000);
                    using var videoCapture = new GdiCaptureWorker.GdiCapture(new(CaptureTargetKind.Window, handle, (uint)process.Id), videoProfile);
                    videoCapture.Capture();
                    int videoX = (int)((point.X - visible.Left) * (double)videoProfile.Width / visible.Width);
                    int videoY = (int)((point.Y - visible.Top) * (double)videoProfile.Height / visible.Height);
                    VerifyEncodedMarker(ffmpeg, videoProfile, videoCapture.Pixels, videoX, videoY);
                }
                Check(GetForegroundWindow() == foreground, "resize leaves foreground unchanged");
            }
            finally { Wait(sizing.RestoreAfterSharing); }
            Check(catalog.ResolveWindow(target.Id)?.Bounds == original, "original outer rectangle restored exactly");
            Check(GetForegroundWindow() == foreground, "restore leaves foreground unchanged");
        }
        finally
        {
            if (!process.HasExited) process.Kill(true);
            process.WaitForExit();
        }
    }

    private static void VerifyEncodedMarker(string ffmpeg, VideoProfile profile, byte[] pixels, int x, int y)
    {
        using var source = new AsyncSource(new FfmpegVideoSource(ffmpeg, new(CaptureTargetKind.Synthetic), profile, pixels));
        var encoded = RunFfmpeg(source.Value.BuildEncoderStartInfo(), pixels);
        var decoder = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-f", "hevc", "-i", "pipe:0",
            "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "bgra", "pipe:1" }) decoder.ArgumentList.Add(arg);
        var decoded = RunFfmpeg(decoder, encoded);
        int index = (y * profile.Width + x) * 4;
        if (decoded.Length != pixels.Length || decoded[index + 2] < 150 || decoded[index + 1] > 100 || decoded[index] > 100)
            throw new InvalidOperationException("Window resize fixture: HEVC-decoded marker does not match the visible frame.");
    }

    private static byte[] RunFfmpeg(ProcessStartInfo start, byte[] input)
    {
        using var process = Process.Start(start) ?? throw new InvalidOperationException("FFmpeg could not start.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var output = new MemoryStream();
        var read = process.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            process.StandardInput.BaseStream.WriteAsync(input, timeout.Token).AsTask().GetAwaiter().GetResult();
            process.StandardInput.Close();
            process.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
            read.GetAwaiter().GetResult();
            if (process.ExitCode != 0) throw new InvalidOperationException("FFmpeg failed: " + errors.GetAwaiter().GetResult());
            return output.ToArray();
        }
        finally
        {
            if (!process.HasExited) process.Kill(true);
            process.WaitForExit();
        }
    }

    private sealed class AsyncSource(FfmpegVideoSource value) : IDisposable
    {
        internal FfmpegVideoSource Value => value;
        public void Dispose() => value.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private static void Wait(Func<bool> condition)
    {
        var timeout = Stopwatch.StartNew();
        while (!condition())
        {
            if (timeout.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("Window resize fixture timed out.");
            Thread.Sleep(20);
        }
    }

    private sealed class Fixture : Form
    {
        internal Fixture() { Text = "Capture bounds fixture"; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; BackColor = Color.White; }
        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams { get { var value = base.CreateParams; value.ExStyle |= 0x08000000; return value; } }
        protected override void OnPaint(PaintEventArgs e) { base.OnPaint(e); e.Graphics.FillRectangle(Brushes.Red, 20, 60, 6, 40); }
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint handle);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ClientToScreen(nint handle, ref Native.POINT point);
}
