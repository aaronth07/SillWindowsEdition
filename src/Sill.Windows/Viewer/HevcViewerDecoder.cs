using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using Sill.Windows.Video;

namespace Sill.Windows.Viewer;

internal sealed class HevcViewerDecoder : IAsyncDisposable
{
    private const int MaxJpegBytes = 32 << 20;
    private readonly Process process;
    private readonly ChildProcessJob job;
    private readonly CancellationTokenRegistration stop;
    private readonly Task stderr;
    private readonly NamedPipeServerStream outputPipe;
    private string decodeMode = "Software HEVC";
    private string? hardwareCandidate;
    private readonly VideoCodec codec;
    private string diagnostic = "";
    internal string DecodeMode => Volatile.Read(ref decodeMode);

    internal Task Completion { get; }
    internal TimeSpan ProcessorTime => process.TotalProcessorTime;

    internal HevcViewerDecoder(string ffmpeg, Action<ViewerVideoFrame> display, CancellationToken ct, HlgVideoFormat? hlg, bool hardwareAcceleration = true, string? hardwareMethod = null,
        VideoCodec codec = VideoCodec.Hevc, Rgb16VideoFormat? rgb16 = null, Sdr10VideoFormat? sdr10 = null, BgraVideoFormat? rawBgra = null)
    {
        this.codec = codec;
        decodeMode = $"Software {codec.ToString().ToUpperInvariant()}";
        if (hardwareAcceleration && hardwareMethod is not (null or "auto" or "none")) hardwareCandidate = hardwareMethod;
        ct.ThrowIfCancellationRequested();
        string pipeName = "sill-video-" + Guid.NewGuid().ToString("N");
        outputPipe = new NamedPipeServerStream(pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 1024 * 1024, 0);
        string outputPath = @"\\.\pipe\" + pipeName;
        var start = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = false, RedirectStandardError = true
        };
        string[] inputArgs = ["-hide_banner", "-y", "-loglevel", "verbose", "-nostats", "-nostdin", "-threads", "4", "-thread_type", "slice", "-flags", "low_delay",
            "-probesize", "32", "-fpsprobesize", "0", "-analyzeduration", "0", "-hwaccel", hardwareAcceleration ? hardwareMethod ?? "auto" : "none",
            "-f", codec == VideoCodec.Av1 ? "ivf" : "hevc", "-i", "pipe:0", "-an", "-filter_threads", "2"];
        string[] outputArgs = rgb16 is { } highPrecision
            ? ["-vf", FormattableString.Invariant($"scale={highPrecision.Width}:{highPrecision.Height}:flags=fast_bilinear:in_color_matrix=bt709:out_range=pc"),
                "-fps_mode", "passthrough", "-c:v", "rawvideo", "-threads:v", "1", "-pix_fmt", "rgba64le", "-flush_packets", "1", "-f", "rawvideo", outputPath]
            : hlg is not null || sdr10 is not null
            ? P010Output(hlg?.Width ?? sdr10!.Value.Width, hlg?.Height ?? sdr10!.Value.Height)
            : rawBgra is { } raw
            ? ["-vf", FormattableString.Invariant($"scale={raw.Width}:{raw.Height}"), "-fps_mode", "passthrough",
               "-c:v", "rawvideo", "-threads:v", "1", "-pix_fmt", "bgra", "-flush_packets", "1", "-f", "rawvideo", outputPath]
            :
            [
            "-vf", "scale=w='min(4096,iw)':h='min(4096,ih)':force_original_aspect_ratio=decrease:force_divisible_by=2",
            "-fps_mode", "passthrough", "-c:v", "bmp", "-threads:v", "1", "-pix_fmt", "bgra",
            "-flush_packets", "1", "-f", "image2pipe", outputPath];
        string[] P010Output(int width, int height) =>
            ["-vf", FormattableString.Invariant($"scale={width}:{height}:flags=fast_bilinear"), "-fps_mode", "passthrough",
                "-c:v", "rawvideo", "-threads:v", "1", "-pix_fmt", "p010le", "-flush_packets", "1", "-f", "rawvideo", outputPath];
        foreach (string option in inputArgs) start.ArgumentList.Add(option);
        foreach (string option in outputArgs) start.ArgumentList.Add(option);
        job = new ChildProcessJob();
        try
        {
            process = Process.Start(start) ?? throw new IOException("Could not start the video decoder.");
        }
        catch { outputPipe.Dispose(); job.Dispose(); throw; }
        try { job.Add(process); }
        catch
        {
            Stop();
            outputPipe.Dispose();
            process.Dispose();
            job.Dispose();
            throw;
        }
        stop = ct.Register(Stop);
        stderr = ReadDiagnosticsAsync(ct, codec);
        void Deliver(ViewerVideoFrame frame) { frame.DecodeMode = DecodeMode; display(frame); }
        Completion = ReadOutputAsync();
        async Task ReadOutputAsync()
        {
            var connected = outputPipe.WaitForConnectionAsync(ct);
            var exited = process.WaitForExitAsync(ct);
            if (await Task.WhenAny(connected, exited).ConfigureAwait(false) == exited && !connected.IsCompleted)
            {
                outputPipe.Dispose();
                try { await connected.ConfigureAwait(false); } catch (Exception error) when (error is IOException or ObjectDisposedException) { }
                throw new IOException("The video decoder exited before opening its output stream.");
            }
            await connected.ConfigureAwait(false);
            if (rgb16 is { } rgb) await ReadRgb16FramesAsync(outputPipe, rgb, Deliver, ct).ConfigureAwait(false);
            else if (sdr10 is { } sdr) await ReadSdr10FramesAsync(outputPipe, sdr, Deliver, ct).ConfigureAwait(false);
            else if (hlg is { } format) await ReadHdrFramesAsync(outputPipe, format, Deliver, ct).ConfigureAwait(false);
            else if (rawBgra is { } bgra) await ReadRawBgraAsync(outputPipe, bgra, Deliver, ct).ConfigureAwait(false);
            else await ReadBgraFramesAsync(outputPipe, Deliver, ct).ConfigureAwait(false);
        }
    }

    private async Task ReadDiagnosticsAsync(CancellationToken ct, VideoCodec codec)
    {
        while (await process.StandardError.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            diagnostic = (diagnostic + "\n" + line) is { Length: > 4096 } longer ? longer[^4096..] : diagnostic + "\n" + line;
            const string prefix = "Using auto hwaccel type ";
            int start = line.IndexOf(prefix, StringComparison.Ordinal);
            if (start >= 0)
                hardwareCandidate = line[(start + prefix.Length)..].Split(' ')[0];
            // The filter input records downloaded hardware frames, after decoder initialization.
            // A software fallback supplies the HEVC decoder's planar YUV format instead.
            if (line.Contains("input from stream", StringComparison.Ordinal) && line.Contains("pixfmt:", StringComparison.Ordinal))
                Volatile.Write(ref decodeMode, hardwareCandidate is not null &&
                    (line.Contains("pixfmt:nv12 ", StringComparison.Ordinal) || line.Contains("pixfmt:p010le ", StringComparison.Ordinal))
                    ? $"Hardware {codec.ToString().ToUpperInvariant()} ({hardwareCandidate})" : $"Software {codec.ToString().ToUpperInvariant()}");
        }
    }

    // BMP supplies dimensions for each raw BGRA frame, including source size changes.
    // Pixels remain bottom-up until copied into the reusable presentation bitmap.
    internal static async Task ReadBgraFramesAsync(Stream input, Action<ViewerVideoFrame> display, CancellationToken ct)
    {
        byte[] header = new byte[54];
        while (true)
        {
            await input.ReadExactlyAsync(header, ct).ConfigureAwait(false);
            int fileSize = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(2));
            int width = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(18));
            int height = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(22));
            if (header[0] != 'B' || header[1] != 'M' ||
                BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(10)) != 54 ||
                BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(14)) != 40 ||
                BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(26)) != 1 ||
                BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(28)) != 32 ||
                BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(30)) != 0 ||
                width is < 2 or > 4096 || height is < 2 or > 4096 || fileSize != 54 + width * height * 4)
                throw new InvalidDataException("The video decoder produced an invalid BGRA frame.");
            byte[]? pixels = ArrayPool<byte>.Shared.Rent(fileSize - 54);
            try
            {
                await input.ReadExactlyAsync(pixels.AsMemory(0, fileSize - 54), ct).ConfigureAwait(false);
                var frame = new ViewerVideoFrame(pixels, bgra: new(width, height));
                pixels = null;
                try { display(frame); } catch { frame.Dispose(); throw; }
            }
            finally { if (pixels is not null) ArrayPool<byte>.Shared.Return(pixels); }
        }
    }

    private static async Task ReadRawBgraAsync(Stream input, BgraVideoFormat format, Action<ViewerVideoFrame> display, CancellationToken ct)
    {
        int length = checked(format.Width * format.Height * 4);
        while (true)
        {
            byte[]? pixels = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                await input.ReadExactlyAsync(pixels.AsMemory(0, length), ct).ConfigureAwait(false);
                var frame = new ViewerVideoFrame(pixels, bgra: format);
                pixels = null;
                try { display(frame); } catch { frame.Dispose(); throw; }
            }
            finally { if (pixels is not null) ArrayPool<byte>.Shared.Return(pixels); }
        }
    }

    internal async ValueTask WriteAsync(byte[] frame, CancellationToken ct, bool endOfFrame = true)
    {
        try { await process.StandardInput.BaseStream.WriteAsync(frame, ct).ConfigureAwait(false); }
        catch (IOException error) { throw new IOException("Video decoder input failed. " + diagnostic, error); }
        // The wire protocol already delimits access units. Tell FFmpeg's elementary
        // stream parser where this one ends so a static desktop needs no later frame.
        if (endOfFrame && codec == VideoCodec.Hevc)
            await process.StandardInput.BaseStream.WriteAsync(new byte[] { 0, 0, 0, 1, 70, 1, 80 }, ct).ConfigureAwait(false);
    }

    internal void CompleteInput() => process.StandardInput.BaseStream.Dispose();

    internal static async Task ReadRgb16FramesAsync(Stream input, Rgb16VideoFormat format, Action<ViewerVideoFrame> display, CancellationToken ct)
    {
        int length = checked(format.Width * format.Height * 8);
        while (true)
        {
            byte[]? pixels = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                await input.ReadExactlyAsync(pixels.AsMemory(0, length), ct).ConfigureAwait(false);
                var frame = new ViewerVideoFrame(pixels, rgb16: format);
                pixels = null;
                try { display(frame); } catch { frame.Dispose(); throw; }
            }
            finally { if (pixels != null) ArrayPool<byte>.Shared.Return(pixels); }
        }
    }

    internal static async Task ReadSdr10FramesAsync(Stream input, Sdr10VideoFormat format, Action<ViewerVideoFrame> display, CancellationToken ct)
    {
        int length = checked(format.Width * format.Height * 3);
        while (true)
        {
            byte[]? pixels = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                await input.ReadExactlyAsync(pixels.AsMemory(0, length), ct).ConfigureAwait(false);
                var frame = new ViewerVideoFrame(pixels, sdr10: format);
                pixels = null;
                try { display(frame); } catch { frame.Dispose(); throw; }
            }
            finally { if (pixels is not null) ArrayPool<byte>.Shared.Return(pixels); }
        }
    }
    // One synthetic, 16 × 16, limited-range BT.2020 Main 10 HLG frame.
    internal const string HdrProbeFrame = "AAAAAUYBEAAAAAFAAQwB//8CIAAAAwCQAAADAAADAB6VmAkAAAABQgEBAiAAAAMAkAAAAwAAAwAeoIhE2WVmq8rwFqEiQSCAAAADAIAAAA8EAAAAAUQBwXPQiQAAASgBrwhg8SPUvA==";

    internal static async Task<bool> SupportsHdrAsync(string ffmpeg, CancellationToken ct, string? hardwareMethod = null)
    {
        return await ProbeAsync(true).ConfigureAwait(false) || await ProbeAsync(false).ConfigureAwait(false);

        async Task<bool> ProbeAsync(bool hardware)
        {
            ct.ThrowIfCancellationRequested();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                await using var decoder = new HevcViewerDecoder(ffmpeg, frame =>
                {
                    using (frame)
                    {
                        ushort sample = BinaryPrimitives.ReadUInt16LittleEndian(frame.Data);
                        ready.TrySetResult(sample is > (64 << 6) and < (940 << 6) && (sample & 63) == 0);
                    }
                }, deadline.Token, new(16, 16, 0), hardware, hardware ? hardwareMethod : null);
                await decoder.WriteAsync(Convert.FromBase64String(HdrProbeFrame), deadline.Token).ConfigureAwait(false);
                decoder.CompleteInput();
                var finished = await Task.WhenAny(ready.Task, decoder.Completion).WaitAsync(deadline.Token).ConfigureAwait(false);
                if (finished != ready.Task) await finished.ConfigureAwait(false);
                return finished == ready.Task && await ready.Task.ConfigureAwait(false);
            }
            catch (Exception exception) when (!ct.IsCancellationRequested &&
                exception is IOException or OperationCanceledException or System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                return false;
            }
        }
    }

    private static async Task ReadHdrFramesAsync(Stream input, HlgVideoFormat format, Action<ViewerVideoFrame> display, CancellationToken ct)
    {
        int length = checked(format.Width * format.Height * 3);
        while (true)
        {
            byte[]? pixels = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                await input.ReadExactlyAsync(pixels.AsMemory(0, length), ct);
                var frame = new ViewerVideoFrame(pixels, format);
                pixels = null;
                try { display(frame); } catch { frame.Dispose(); throw; }
            }
            finally
            {
                if (pixels is not null) ArrayPool<byte>.Shared.Return(pixels);
            }
        }
    }

    private static ReadOnlySpan<byte> StartOfImage => [0xff, 0xd8];
    private static ReadOnlySpan<byte> EndOfImage => [0xff, 0xd9];

    internal static async Task ReadFramesAsync(Stream input, Action<byte[]> display, CancellationToken ct)
    {
        var buffer = new byte[32 * 1024];
        using var jpeg = new MemoryStream();
        bool inImage = false, previousFF = false;
        while (true)
        {
            int count = await input.ReadAsync(buffer, ct);
            if (count == 0) break;
            int offset = 0;
            while (offset < count)
            {
                byte marker = inImage ? (byte)0xd9 : (byte)0xd8;
                int end;
                if (previousFF && buffer[offset] == marker) end = offset + 1;
                else
                {
                    int match = buffer.AsSpan(offset, count - offset).IndexOf(inImage ? EndOfImage : StartOfImage);
                    end = match < 0 ? -1 : offset + match + 2;
                }
                int next = end < 0 ? count : end;
                if (inImage)
                {
                    if (jpeg.Length + next - offset > MaxJpegBytes)
                        throw new InvalidDataException("The video decoder produced an oversized frame.");
                    jpeg.Write(buffer, offset, next - offset);
                    if (end >= 0)
                    {
                        display(jpeg.ToArray());
                        jpeg.SetLength(0);
                        inImage = false;
                    }
                }
                else if (end >= 0)
                {
                    jpeg.Write(StartOfImage);
                    inImage = true;
                }
                previousFF = buffer[next - 1] == 0xff;
                offset = next;
            }
        }
        ct.ThrowIfCancellationRequested();
        throw new IOException("The video decoder closed unexpectedly.");
    }

    private void Stop()
    {
        outputPipe.Dispose();
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Dispose();
        Stop();
        try { await Task.WhenAll(Completion, stderr, process.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception error) when (error is IOException or OperationCanceledException or TimeoutException or ArgumentException or ObjectDisposedException) { }
        finally { outputPipe.Dispose(); process.Dispose(); job.Dispose(); }
    }
}

internal readonly record struct BgraVideoFormat(int Width, int Height, bool TopDown = false);

internal sealed class ViewerVideoFrame(byte[] data, HlgVideoFormat? hlg = null, BgraVideoFormat? bgra = null,
    Rgb16VideoFormat? rgb16 = null, Sdr10VideoFormat? sdr10 = null) : IDisposable
{
    private byte[]? buffer = data;
    internal byte[] Data => buffer ?? throw new ObjectDisposedException(nameof(ViewerVideoFrame));
    internal HlgVideoFormat? Hlg => hlg;
    internal BgraVideoFormat? Bgra => bgra;
    internal Rgb16VideoFormat? Rgb16 => rgb16;
    internal Sdr10VideoFormat? Sdr10 => sdr10;
    internal string DecodeMode { get; set; } = "Software HEVC";
    internal VideoPictureInfo? EncodedPicture { get; set; }

    public void Dispose()
    {
        var pixels = Interlocked.Exchange(ref buffer, null);
        if ((hlg is not null || bgra is not null || rgb16 is not null || sdr10 is not null) && pixels is not null) ArrayPool<byte>.Shared.Return(pixels);
    }
}
