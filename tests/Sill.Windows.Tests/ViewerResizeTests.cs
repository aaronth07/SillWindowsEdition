using Sill.Windows.Video;
using Sill.Windows.Viewer;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class ViewerResizeTests
{
    internal static async Task FramingAsync()
    {
        byte[] picture = [0xff, 0xd8, 11, 0xff, 0, 22, 0xff, 0xd9];
        byte[] second = [0xff, 0xd8, 33, 0xff, 0xd9];
        for (int chunk = 1; chunk < 12; chunk++)
        {
            using var stream = new ChunkStream([0, 3, 0xff, 0, .. picture, .. second, 0xff, 0xd8], chunk);
            var frames = new List<byte[]>();
            try { await HevcViewerDecoder.ReadFramesAsync(stream, frames.Add, default); }
            catch (IOException error) when (error.Message.Contains("closed unexpectedly", StringComparison.Ordinal)) { }
            Check(frames.Count == 2 && frames[0].SequenceEqual(picture) && frames[1].SequenceEqual(second),
                "JPEG stream accepts split markers and discards incomplete trailing data");
        }
    }

    internal static async Task ChangingFormatAsync(string ffmpeg)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var segmentLock = new SemaphoreSlim(0);
        Size expected = Size.Empty;
        var gate = new object();
        await using var viewer = new ViewerVideoSession(ffmpeg, frame =>
        {
            using var ownedFrame = frame;
            lock (gate)
            {
                if (expected.IsEmpty) return;
                Check(frame.Bgra is not null, "SDR frames use raw BGRA pixels");
                if (frame.Bgra is not { } dimensions || new Size(dimensions.Width, dimensions.Height) != expected) return;
                expected = Size.Empty;
                segmentLock.Release();
            }
        }, () => { }, false, timeout.Token);
        foreach (var size in new[] { new Size(320, 180), new Size(240, 360), new Size(2304, 720), new Size(320, 180) })
        {
            lock (gate) expected = size;
            await using var source = new FfmpegVideoSource(ffmpeg, new(CaptureTargetKind.Synthetic), new(size.Width, size.Height, 15, 2_000_000));
            using var segment = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var sending = source.RunAsync(async (packet, ct) =>
            {
                if (packet.ParameterSets != null && !await viewer.ConfigureAsync(packet.ParameterSets))
                    throw new InvalidDataException("Missing video format.");
                await viewer.WriteAsync(packet.Payload, packet.IsKeyframe, ct);
            }, segment.Token);
            try
            {
                var received = segmentLock.WaitAsync(timeout.Token);
                var ended = await Task.WhenAny(received, viewer.Completion, sending);
                await ended;
                Check(ended == received, "decoder returns image at newly negotiated dimensions");
            }
            finally
            {
                await segment.CancelAsync();
                try { await sending; }
                catch (OperationCanceledException) when (segment.IsCancellationRequested) { }
            }
        }
    }

    private sealed class ChunkStream(byte[] bytes, int size) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(size, buffer.Length)], cancellationToken);
    }
}
