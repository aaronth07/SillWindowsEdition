using System.Drawing;
using Sill.Windows.Desktop;
using Sill.Windows.Video;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class DesktopImageTests
{
    internal static async Task CheckStreamPreviewsAsync()
    {
        var window = new CaptureTarget(CaptureTargetKind.Window, 1);
        var monitor = new CaptureTarget(CaptureTargetKind.Monitor, 1);
        var profile = new VideoProfile(358, 662);
        var frame = new byte[profile.Width * profile.Height * 4];
        new Random(42).NextBytes(frame);
        await using var source = new FfmpegVideoSource("ffmpeg", window, profile);
        using var input = new MemoryStream(frame);
        using var output = new MemoryStream();
        await source.PumpAsync(input, output, default);
        Check(output.ToArray().SequenceEqual(frame), "portrait stream is byte identical after preview sampling");
        var preview = source.TakePreview() ?? throw new InvalidOperationException("Missing portrait preview.");
        Check(preview.Height == 320 && preview.Width == 173, "portrait preview preserves aspect ratio");
        for (int y = 0; y < preview.Height; y++)
        {
            int row = y * profile.Height / preview.Height * profile.Width;
            int x = preview.Width - 1;
            int pixel = row + x * profile.Width / preview.Width;
            Check(frame.AsSpan(pixel * 4, 4).SequenceEqual(preview.Pixels.AsSpan((y * preview.Width + x) * 4, 4)),
                "preview row crosses capture pipe batches correctly");
        }
        using var partial = new MemoryStream(frame, 0, frame.Length - 1);
        await source.PumpAsync(partial, Stream.Null, default);
        Check(source.TakePreview() is null, "a truncated frame never becomes a thumbnail");
        foreach (var target in new[] { monitor, window })
        {
            var format = target == monitor ? profile : profile with { DynamicRange = VideoDynamicRange.Hlg };
            await using var bypass = new FfmpegVideoSource("ffmpeg", target, format);
            using var bytes = new MemoryStream(frame);
            using var copy = new MemoryStream();
            await bypass.PumpAsync(bytes, copy, default);
            Check(bypass.TakePreview() is null && copy.ToArray().SequenceEqual(frame), "desktop and HDR skip BGRA previews");
        }
        Console.WriteLine("PASS selected-window preview sampling, truncated frame, monitor and HDR isolation");
    }

    internal static async Task RunNativeAsync()
    {
        if (!DesktopSession.IsAvailable)
        {
            Console.WriteLine("SKIP window thumbnail fixture: desktop capture is unavailable.");
            return;
        }
        var ready = new TaskCompletionSource<System.Windows.Forms.Form>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                using var form = new Fixture { Text = "Capture fixture", BackColor = Color.Red, ShowInTaskbar = false,
                    FormBorderStyle = System.Windows.Forms.FormBorderStyle.None,
                    StartPosition = System.Windows.Forms.FormStartPosition.Manual, Bounds = new(40, 40, 320, 180) };
                form.Shown += (_, _) => ready.TrySetResult(form);
                System.Windows.Forms.Application.Run(form);
            }
            catch (Exception error) { ready.TrySetException(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var fixture = await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            var window = new DesktopWindow(1, "Fixture", "Fixture", "fixture.app", new(40, 40, 320, 180), fixture.Handle, Environment.ProcessId);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var target = new CaptureTarget(CaptureTargetKind.Window, window.Handle, (uint)window.ProcessId);
            var profile = new VideoProfile(640, 360);
            using var capture = new GdiCaptureWorker.GdiCapture(target, profile);
            capture.Capture();
            await using var video = new FfmpegVideoSource("ffmpeg", target, profile);
            using var input = new MemoryStream(capture.Pixels);
            using var output = new MemoryStream();
            await video.PumpAsync(input, output, timeout.Token);
            Check(output.ToArray().SequenceEqual(capture.Pixels), "preview leaves the encoder input intact");
            var preview = video.TakePreview() ?? throw new InvalidOperationException("Missing active stream preview.");
            Check(video.TakePreview() is null, "preview is consumed only once");
            byte[]? jpeg = await DesktopImages.ThumbnailAsync(preview.Pixels, preview.Width, preview.Height);
            Check(jpeg is { Length: > 4 } && jpeg[0] == 0xff && jpeg[1] == 0xd8, "generated window captured as JPEG");
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0))) { writer.WriteBytes(jpeg!); await writer.StoreAsync(); await writer.FlushAsync(); writer.DetachStream(); }
            var decoder = await BitmapDecoder.CreateAsync(stream);
            using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
            Check(bitmap.PixelWidth == 320 && bitmap.PixelHeight == 180, "thumbnail dimensions");
            var bytes = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
            var buffer = global::Windows.Security.Cryptography.CryptographicBuffer.CreateFromByteArray(bytes);
            bitmap.CopyToBuffer(buffer);
            global::Windows.Security.Cryptography.CryptographicBuffer.CopyToByteArray(buffer, out bytes);
            int center = (90 * 320 + 160) * 4;
            Check(bytes[center + 2] > 180 && bytes[center + 1] < 70 && bytes[center] < 70, "thumbnail contains generated red window");
            Console.WriteLine("PASS nonactivating generated window thumbnail capture");
        }
        finally
        {
            fixture.BeginInvoke(() => fixture.Close());
            Check(thread.Join(TimeSpan.FromSeconds(10)), "thumbnail fixture closes");
        }
    }

    private sealed class Fixture : System.Windows.Forms.Form
    {
        protected override bool ShowWithoutActivation => true;
    }
}
