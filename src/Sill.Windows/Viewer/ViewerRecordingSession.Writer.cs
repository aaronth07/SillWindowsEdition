using Sill.Windows.Protocol;

namespace Sill.Windows.Viewer;

internal sealed partial class ViewerRecordingSession
{
    private async Task WriteRecordingAsync(RecordingRun active)
    {
        var files = new List<string>();
        var preroll = new List<RecordingPacket>();
        var pcm = new List<(long Frame, ReadOnlyMemory<byte> Bytes)>();
        var diskSamples = new Queue<(double Seconds, long Bytes)>();
        using var sound = new RecordingAudio((frame, bytes) => pcm.Add((frame, bytes)));
        var timeline = new RecordingTimeline();
        byte[]? parameters = null, writtenParameters = null, soundFormat = null;
        RecordingMovieWriter? writer = null;
        string basename = $"Sill {clock.GetLocalNow():yyyy-MM-dd HH-mm-ss} {Guid.NewGuid().ToString("N")[..8]}";
        double light = active.Start + 3, partStart = 0, lastAsk = double.NegativeInfinity;
        double lastDiskCheck = double.NegativeInfinity, lastUiUpdate = double.NegativeInfinity, lastVideoArrival = light;
        long prerollBytes = 0, completedBytes = 0, currentBytes = 0;
        bool needsKey = true, announced = false;
        string? failure = null, warning = null;
        var token = active.Abort.Token;
        try
        {
            Directory.CreateDirectory(active.Directory);
            if (getSpace(active.Directory) is < 1_500_000_000)
                throw new IOException("At least 1.5 GB of free space is needed to start recording.");
            await foreach (var packet in active.Queue.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                lock (gate)
                {
                    active.BufferedBytes -= packet.Payload.Length;
                    if (packet.Kind is null && !packet.Reset) active.TickQueued = false;
                }
                if (packet.Reset)
                {
                    sound.Reset();
                    if (soundFormat is not null) sound.Receive(soundFormat, TimeSpan.Zero);
                    ClearPreroll();
                    needsKey = true;
                    timeline.NewPictureChain();
                    continue;
                }
                if (packet.Kind == MessageKind.ParameterSets)
                {
                    if (packet.Payload.Length == 0)
                    {
                        parameters = null;
                        needsKey = true;
                        ClearPreroll();
                        timeline.NewPictureChain();
                        continue;
                    }
                    if (parameters is null || !parameters.AsSpan().SequenceEqual(packet.Payload))
                    {
                        parameters = packet.Payload;
                        needsKey = true;
                        ClearPreroll();
                        timeline.NewPictureChain();
                    }
                    continue;
                }
                if (packet.Kind == MessageKind.Audio && packet.Payload is [1, ..])
                {
                    soundFormat = packet.Payload;
                    if (writer is not null) sound.Receive(soundFormat, TimeSpan.Zero);
                    continue;
                }
                if (packet.Arrival < light)
                {
                    if (packet.Kind == MessageKind.Frame && parameters is not null && packet.Arrival >= light - 1)
                    {
                        if (packet.Key) ClearPreroll();
                        if (packet.Key || preroll.Count > 0)
                        {
                            if (prerollBytes <= (32 << 20) - packet.Payload.Length && preroll.Count < 240)
                            {
                                preroll.Add(packet);
                                prerollBytes += packet.Payload.Length;
                            }
                            else ClearPreroll();
                        }
                    }
                    if (packet.Arrival >= light - 1) AskForKeyframe(packet.Arrival);
                    RefreshStatus(packet.Arrival);
                    continue;
                }
                if (!announced)
                {
                    reportRecording(true);
                    announced = true;
                }
                if (writer is null && preroll.Count > 0)
                {
                    var last = preroll[^1];
                    timeline.Start(last.Stamp, last.Arrival, light);
                    foreach (var pre in preroll) await Video(pre).ConfigureAwait(false);
                    ClearPreroll();
                }
                if (packet.Kind == MessageKind.Frame && parameters is not null)
                    await Video(packet).ConfigureAwait(false);
                if (packet.Kind == MessageKind.Audio && writer is not null && !needsKey && soundFormat is not null)
                {
                    var t = timeline.Audio(packet.Stamp, packet.Arrival) - partStart;
                    sound.Receive(packet.Payload, TimeSpan.FromSeconds(t), TimeSpan.FromSeconds(timeline.End(packet.Arrival) - partStart));
                    foreach (var block in pcm)
                        await writer.WriteAudioAsync(block.Bytes, block.Frame / 48000d, token).ConfigureAwait(false);
                    pcm.Clear();
                }
                if (needsKey || packet.Arrival - lastVideoArrival >= 4 && packet.Arrival - lastAsk >= 4)
                    AskForKeyframe(packet.Arrival);
                if (writer is null && packet.Arrival - light >= 10)
                    throw new IOException("The host did not send a video keyframe in time to start recording.");
                if (packet.Arrival - lastDiskCheck >= 5)
                {
                    lastDiskCheck = packet.Arrival;
                    long? free = getSpace(active.Directory);
                    if (free is < 1_000_000_000)
                    {
                        lock (gate) CloseInput(active, "Recording stopped because less than 1 GB of space remains.");
                        break;
                    }
                    long bytes = completedBytes + (writer is null ? 0 : FileLength(writer.OutputPath));
                    while (diskSamples.TryPeek(out var old) && packet.Arrival - old.Seconds > 30) diskSamples.Dequeue();
                    double rate = diskSamples.TryPeek(out var first)
                        ? (bytes - first.Bytes) / (packet.Arrival - first.Seconds) : 0;
                    diskSamples.Enqueue((packet.Arrival, bytes));
                    warning = SpaceWarning(free, rate);
                }
                if (packet.Kind is null && writer is not null && active.Sound)
                {
                    // Keep AAC and recoverable fragments moving on a silent host. Allow delayed audio
                    // two seconds to arrive before committing a gap to the output.
                    long through = (long)Math.Floor((timeline.End(packet.Arrival) - partStart - 2) * RecordingAudio.SampleRate);
                    if (through - sound.EndFrame >= RecordingAudio.SampleRate / 2)
                    {
                        await writer.AdvanceSilenceAsync(through / (double)RecordingAudio.SampleRate, token).ConfigureAwait(false);
                        sound.SkipPastSilence(through);
                    }
                }
                RefreshStatus(packet.Arrival);
            }
        }
        catch (Exception error) when (RecordingFailure(error)) { failure = Describe(error); }
        finally
        {
            lock (gate) CloseInput(active);
            try { await FinishPart(active.Stopped).ConfigureAwait(false); }
            catch (Exception error) when (RecordingFailure(error)) { failure ??= Describe(error); }
            string? detail = failure ?? active.Reason;
            files.RemoveAll(path => !File.Exists(path) || FileLength(path) == 0);
            long bytes = files.Sum(FileLength);
            var phase = detail is not null ? ViewerRecordingPhase.Failed :
                files.Count == 0 ? ViewerRecordingPhase.Idle : ViewerRecordingPhase.Saved;
            // Deliver the stop notification before allowing a subsequent recording on this connection.
            try { if (announced) reportRecording(false); }
            finally
            {
                lock (gate)
                {
                    state = new(phase, TimeSpan.FromSeconds(timeline.Started ? Math.Max(0, timeline.End(active.Stopped)) : 0),
                        0, files.AsReadOnly(), detail, bytes);
                    run = null;
                }
                active.Abort.Dispose();
                Changed?.Invoke();
            }
        }

        void ClearPreroll() { preroll.Clear(); prerollBytes = 0; }
        void AskForKeyframe(double arrival)
        {
            if (arrival - lastAsk < 1) return;
            lock (gate) { if (!active.Accepting || source is null) return; }
            lastAsk = arrival;
            requestKeyframe();
        }
        void RefreshStatus(double arrival)
        {
            if (arrival - lastUiUpdate < .4) return;
            lastUiUpdate = arrival;
            if (writer is not null) currentBytes = FileLength(writer.OutputPath);
            var phase = writer is not null ? ViewerRecordingPhase.Recording :
                arrival >= light ? ViewerRecordingPhase.WaitingForKeyframe : ViewerRecordingPhase.Countdown;
            Update(active, new(phase, TimeSpan.FromSeconds(timeline.Started ? Math.Max(0, timeline.End(arrival)) : 0),
                (int)Math.Clamp(Math.Ceiling(light - arrival), 0, 3), files.ToArray(), warning, completedBytes + currentBytes));
        }
        async Task Video(RecordingPacket packet)
        {
            if (needsKey && !packet.Key) return;
            if (!timeline.Started) timeline.Start(packet.Stamp, packet.Arrival, packet.Arrival);
            double? position = timeline.Video(packet.Stamp, packet.Arrival);
            if (position is not { } t) return;
            if (writer is not null && !writtenParameters!.AsSpan().SequenceEqual(parameters))
                await FinishAt(t - partStart).ConfigureAwait(false);
            if (writer is null)
            {
                string part = files.Count == 0 ? "" : $" part {files.Count + 1}";
                string path = Path.Combine(active.Directory, basename + part + ".mp4");
                writer = await RecordingMovieWriter.StartAsync(ffmpeg, path, parameters!, active.Sound, token).ConfigureAwait(false);
                files.Add(writer.OutputPath);
                writtenParameters = parameters;
                partStart = t;
                sound.BeginPart();
                if (active.Sound && soundFormat is not null) sound.Receive(soundFormat, TimeSpan.Zero);
            }
            await writer.WriteVideoAsync(packet.Payload, packet.Key, t - partStart, token).ConfigureAwait(false);
            needsKey = false;
            lastVideoArrival = packet.Arrival;
        }
        Task FinishPart(double arrival) => FinishAt(timeline.Started ? timeline.End(arrival) - partStart : 0);
        async Task FinishAt(double end)
        {
            var current = writer;
            writer = null;
            if (current is null) return;
            try { await current.CompleteAsync(end, token).ConfigureAwait(false); }
            finally
            {
                await current.DisposeAsync().ConfigureAwait(false);
                completedBytes += FileLength(current.OutputPath);
                currentBytes = 0;
            }
        }
    }

    private static bool RecordingFailure(Exception error) => error is IOException or UnauthorizedAccessException or
        ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or
        OperationCanceledException or TimeoutException or OverflowException or NotSupportedException or
        DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or InvalidDataException;

    private static string Describe(Exception error) => error is OperationCanceledException or TimeoutException
        ? "The recording writer timed out. Any completed movie fragments were kept."
        : error is UnauthorizedAccessException ? "Windows denied access to the recording folder." : error.Message;

    internal static string? SpaceWarning(long? free, double bytesPerSecond)
    {
        if (free is null) return null;
        if (bytesPerSecond > 0 && (free.Value - 1_000_000_000) / bytesPerSecond < 300)
            return "Less than five minutes of recording space remain at the current rate.";
        return free < 3_000_000_000 ? "Recording space is low." : null;
    }

    private static long FileLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return 0; }
    }
}
