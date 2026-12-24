using Sill.Windows.Video;
using System.Buffers.Binary;

namespace Sill.Windows.Viewer;

internal sealed class ViewerHdrDecodeException(Exception? cause = null)
    : IOException("HDR decoding repeatedly failed. Reconnect in SDR.", cause);

// Decoder output dimensions and color handling are fixed for one HEVC configuration.
internal sealed class ViewerVideoSession(string ffmpeg, Action<ViewerVideoFrame> display, Action clear,
    bool hdrEnabled, CancellationToken lifetime, bool hardwareAcceleration = true, string? hardwareMethod = null,
    bool highPrecisionOutput = false, ViewerKeyframeRecovery? recovery = null) : IAsyncDisposable
{
    private readonly TaskCompletionSource failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim gate = new(1);
    private readonly List<byte[]> replay = [];
    private HevcViewerDecoder? current;
    private HevcConfiguration? configuration;
    private byte[]? av1Configuration;
    private bool recoveryPending, softwareOnly = !hardwareAcceleration, canReplay;
    private int replayBytes;
    private int hdrFailures;
    private TaskCompletionSource? firstHdrFrame;

    internal Task Completion => failure.Task;

    internal async ValueTask ChangeSourceAsync(bool active)
    {
        await gate.WaitAsync(lifetime).ConfigureAwait(false);
        try
        {
            // A new source can reuse the codec description, but never the old reference frames.
            await RetireAsync().ConfigureAwait(false);
            replay.Clear(); replayBytes = 0; canReplay = false;
            hdrFailures = 0;
            recoveryPending = true;
            clear();
            recovery?.ReportKeyframe();
            if (active) recovery?.AwaitKeyframe(Environment.TickCount64);
        }
        finally { gate.Release(); }
    }

    internal async ValueTask<bool> ConfigureAsync(byte[] payload)
    {
        await gate.WaitAsync(lifetime).ConfigureAwait(false);
        try
        {
            if (Av1Ivf.IsConfiguration(payload))
            {
                if (av1Configuration?.AsSpan().SequenceEqual(payload) == true) return true;
                await RetireAsync().ConfigureAwait(false);
                configuration = null;
                av1Configuration = payload.ToArray();
                hdrFailures = 0;
                replay.Clear(); replayBytes = 0; canReplay = false;
                if (!recoveryPending) clear();
                return true;
            }
            var next = HevcConfiguration.Parse(payload);
            if (next is null || next.UnsupportedHdr || (next.Hlg is not null && !hdrEnabled))
            {
                await InvalidateAsync().ConfigureAwait(false);
                if (hdrEnabled && next?.UnsupportedHdr == true && ++hdrFailures >= 2)
                    throw new ViewerHdrDecodeException();
                return false;
            }
            if (next.Matches(configuration)) return true;
            await RetireAsync().ConfigureAwait(false);
            replay.Clear(); replayBytes = 0; canReplay = false;
            configuration = next;
            if (next.Hlg is null) hdrFailures = 0;
            recovery?.AwaitKeyframe(Environment.TickCount64);
            av1Configuration = null;
            if (!recoveryPending) clear();
            return true;
        }
        finally { gate.Release(); }
    }

    // A return value of null means the delta frame was dropped pending a keyframe.
    internal async ValueTask<bool?> WriteAsync(byte[] payload, bool keyframe, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (configuration is null && av1Configuration is null)
            {
                await InvalidateAsync().ConfigureAwait(false);
                return false;
            }
            if (current is null && !keyframe) return null;
            byte[] frame;
            if (av1Configuration != null ? !TryReadAv1(payload, keyframe, out frame) :
                !configuration!.TryReadFrame(payload, keyframe, out frame))
            {
                await RetireAsync().ConfigureAwait(false);
                if (configuration?.Hlg is not null && keyframe && ++hdrFailures >= 2)
                    throw new ViewerHdrDecodeException();
                replay.Clear(); replayBytes = 0; canReplay = false;
                if (!recoveryPending) clear();
                recoveryPending = true;
                return false;
            }
            if (keyframe) { replay.Clear(); replayBytes = 0; canReplay = true; }
            if (canReplay && !softwareOnly)
            {
                if (replay.Count == 120 || replayBytes > (32 << 20) - frame.Length)
                {
                    replay.Clear(); replayBytes = 0; canReplay = false;
                }
                else { replay.Add(frame); replayBytes += frame.Length; }
            }
            try
            {
                if (current is null) await StartAsync(ct).ConfigureAwait(false);
                await current!.WriteAsync(frame, ct).ConfigureAwait(false);
            }
            catch (IOException error) when (!ct.IsCancellationRequested && !lifetime.IsCancellationRequested)
            {
                if (!await RecoverDecoderAsync(error, ct).ConfigureAwait(false)) return false;
            }
            recoveryPending = false;
            return true;
        }
        finally { gate.Release(); }
    }

    private static bool TryReadAv1(byte[] payload, bool keyframe, out byte[] frame)
    {
        frame = payload;
        return keyframe && Av1Ivf.IsFrame(payload);
    }

    private async ValueTask StartAsync(CancellationToken ct)
    {
        Sdr10VideoFormat? sdr10 = highPrecisionOutput ? configuration?.Sdr10 : null;
        Rgb16VideoFormat? rgb16 = highPrecisionOutput && sdr10 is null ? configuration?.Rgb16 : null;
        if (sdr10 is { } native && Math.Max(native.Width, native.Height) > 4096)
        {
            int longest = Math.Max(native.Width, native.Height);
            sdr10 = native with { Width = Math.Max(2, native.Width * 4096 / longest & ~1), Height = Math.Max(2, native.Height * 4096 / longest & ~1) };
        }
        VideoPictureInfo? picture = configuration?.Picture;
        if (av1Configuration is { } av1)
        {
            picture = new(BinaryPrimitives.ReadUInt16LittleEndian(av1.AsSpan(20)),
                BinaryPrimitives.ReadUInt16LittleEndian(av1.AsSpan(22)), av1[5], av1[6] == 1, "AV1");
            if (highPrecisionOutput && picture.Value.BitDepth == 10)
                rgb16 = new(picture.Value.Width, picture.Value.Height);
        }
        if (rgb16 is { } format && Math.Max(format.Width, format.Height) > 4096)
        {
            int longest = Math.Max(format.Width, format.Height);
            rgb16 = new(Math.Max(2, format.Width * 4096 / longest & ~1), Math.Max(2, format.Height * 4096 / longest & ~1));
        }
        var first = firstHdrFrame = configuration?.Hlg is null ? null : new(TaskCreationOptions.RunContinuationsAsynchronously);
        void Deliver(ViewerVideoFrame frame)
        {
            frame.EncodedPicture = picture;
            if (first is not null)
            {
                Interlocked.Exchange(ref hdrFailures, 0);
                first.TrySetResult();
            }
            display(frame);
        }
        var decoder = new HevcViewerDecoder(ffmpeg, Deliver, lifetime, ScaleForViewer(configuration?.Hlg), !softwareOnly,
            softwareOnly ? null : hardwareMethod, av1Configuration != null ? VideoCodec.Av1 : VideoCodec.Hevc, rgb16, sdr10, configuration?.RawBgra);
        current = decoder;
        _ = ObserveFailureAsync(decoder, first);
        await decoder.WriteAsync(av1Configuration is { } config ? config[8..] : configuration!.AnnexB, ct, endOfFrame: false).ConfigureAwait(false);
    }

    private async ValueTask RecoverSoftwareAsync(CancellationToken ct)
    {
        await RetireAsync().ConfigureAwait(false);
        softwareOnly = true;
        await StartAsync(ct).ConfigureAwait(false);
        foreach (byte[] frame in replay) await current!.WriteAsync(frame, ct).ConfigureAwait(false);
        replay.Clear(); replayBytes = 0;
    }

    private async ValueTask<bool> RecoverDecoderAsync(IOException error, CancellationToken ct)
    {
        if (!softwareOnly && canReplay)
        {
            try { await RecoverSoftwareAsync(ct).ConfigureAwait(false); return true; }
            catch (IOException retryError) when (configuration?.Hlg is not null && !ct.IsCancellationRequested)
            {
                throw new ViewerHdrDecodeException(retryError);
            }
        }
        if (softwareOnly)
        {
            if (configuration?.Hlg is null) throw error;
            if (Interlocked.Increment(ref hdrFailures) >= 2) throw new ViewerHdrDecodeException(error);
        }
        await RetireAsync().ConfigureAwait(false);
        softwareOnly = true;
        recovery?.ReportDamage(Environment.TickCount64);
        return false;
    }

    private static HlgVideoFormat? ScaleForViewer(HlgVideoFormat? hlg)
    {
        if (hlg is not { } format) return null;
        int longest = Math.Max(format.Width, format.Height);
        if (longest <= 4096) return format;
        return format with
        {
            Width = Math.Max(2, format.Width * 4096 / longest & ~1),
            Height = Math.Max(2, format.Height * 4096 / longest & ~1)
        };
    }

    private async Task ObserveFailureAsync(HevcViewerDecoder decoder, TaskCompletionSource? first)
    {
        try
        {
            if (first is not null)
            {
                // FFmpeg can accept a damaged access unit without exiting or producing any output.
                try { await Task.WhenAny(first.Task, decoder.Completion).WaitAsync(TimeSpan.FromSeconds(6), lifetime).ConfigureAwait(false); }
                catch (TimeoutException error) { throw new IOException("Timed out waiting for the first HDR picture.", error); }
            }
            await decoder.Completion.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (lifetime.IsCancellationRequested) return;
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!ReferenceEquals(current, decoder) || lifetime.IsCancellationRequested) return;
                if (error is IOException io && (configuration is not null || av1Configuration is not null))
                {
                    try { await RecoverDecoderAsync(io, lifetime).ConfigureAwait(false); }
                    catch (Exception recoveryError) { failure.TrySetException(recoveryError); }
                }
                else failure.TrySetException(error);
            }
            finally { gate.Release(); }
        }
    }

    private async ValueTask InvalidateAsync()
    {
        configuration = null;
        av1Configuration = null;
        replay.Clear(); replayBytes = 0; canReplay = false;
        await RetireAsync().ConfigureAwait(false);
        if (recoveryPending) return;
        recoveryPending = true;
        clear();
    }

    private async ValueTask RetireAsync()
    {
        var previous = current;
        current = null;
        firstHdrFrame?.TrySetResult();
        firstHdrFrame = null;
        if (previous != null) await previous.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try { await RetireAsync().ConfigureAwait(false); replay.Clear(); }
        finally { gate.Release(); }
    }
}
