using System.Threading.Channels;
using Sill.Windows.Protocol;

namespace Sill.Windows.Viewer;

internal enum ViewerRecordingPhase { Idle, Countdown, WaitingForKeyframe, Recording, Saving, Saved, Failed }

internal sealed record ViewerRecordingStatus(ViewerRecordingPhase Phase, TimeSpan Elapsed, int CountdownSeconds,
    IReadOnlyList<string> Files, string? Detail, long Bytes)
{
    internal bool IsActive => Phase is ViewerRecordingPhase.Countdown or ViewerRecordingPhase.WaitingForKeyframe
        or ViewerRecordingPhase.Recording or ViewerRecordingPhase.Saving;
}

// One receiver per authenticated viewer connection. Only configuration is retained before Start.
internal sealed partial class ViewerRecordingSession(string ffmpeg, Action requestKeyframe, Action<bool> reportRecording,
    TimeProvider? time = null, Func<string, long?>? availableBytes = null) : IAsyncDisposable
{
    private const int QueueBytes = 48 << 20;
    private const int QueueEntries = 512;
    private readonly object gate = new();
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private readonly Func<string, long?> getSpace = availableBytes ?? AvailableBytes;
    private RecordingRun? run;
    private SourceChoice? source;
    private bool disposed;
    private byte[]? configuration, audioFormat;
    private ViewerRecordingStatus state = new(ViewerRecordingPhase.Idle, default, 0, [], null, 0);
    internal ViewerRecordingStatus State { get { lock (gate) return state; } }
    internal event Action? Changed;
    private double Now => clock.GetElapsedTime(0, clock.GetTimestamp()).TotalSeconds;

    internal void Start(string directory, bool sound)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            throw new ArgumentException("Choose a recording folder.");
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (run is not null) throw new InvalidOperationException("A recording is already in progress.");
            if (source is null) throw new InvalidOperationException("Select an available window or desktop to record.");
            var next = new RecordingRun(directory, sound, Now);
            run = next;
            state = new(ViewerRecordingPhase.Countdown, default, 3, [], null, 0);
            if (configuration is not null) Enqueue(next, new(MessageKind.ParameterSets, configuration, 0, false, Now));
            if (sound && audioFormat is not null) Enqueue(next, new(MessageKind.Audio, audioFormat, 0, false, Now));
            next.Timer = clock.CreateTimer(_ => Tick(next), null, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(200));
            next.Work = Task.Run(() => WriteRecordingAsync(next));
        }
        Changed?.Invoke();
    }

    internal void UpdateCatalog(RemoteCatalog catalog)
    {
        var selected = SourceChoice.Parse(catalog.Active);
        var next = catalog.Locked == true || catalog.OffConsole == true || selected?.Kind == SourceKind.None ? null : selected;
        lock (gate)
        {
            if (source == next) return;
            source = next;
            // Codec descriptions remain valid until the host replaces them. No pictures or
            // sound samples cross this boundary, even if a host reuses the same audio epoch.
            if (run is { Accepting: true } active) Enqueue(active, new(null, [], 0, false, Now, Reset: true));
        }
    }

    internal void InvalidateVideo()
    {
        lock (gate)
        {
            configuration = null;
            if (run is { Accepting: true } active) Enqueue(active, new(MessageKind.ParameterSets, [], 0, false, Now));
        }
    }

    internal void Receive(WireMessage message)
    {
        lock (gate)
        {
            if (source is null || disposed) return;
            bool format = message.Kind == MessageKind.Audio && message.Payload is [1, ..];
            if (message.Kind == MessageKind.ParameterSets)
            {
                if (configuration is not null && configuration.AsSpan().SequenceEqual(message.Payload)) return;
                configuration = message.Payload;
            }
            if (format && message.Payload.Length <= AudioMessage.MaxFormatPayload) audioFormat = message.Payload;
            if (run is not { Accepting: true } active || message.Kind == MessageKind.Audio && !active.Sound) return;
            if (active.BufferedBytes > QueueBytes - message.Payload.Length || active.Queue.Reader.Count >= QueueEntries)
            {
                CloseInput(active, "Recording stopped because storage could not keep up with the stream.");
                return;
            }
            byte[] payload = message.Kind == MessageKind.Frame ? (byte[])message.Payload.Clone() : message.Payload;
            Enqueue(active, new(message.Kind, payload, message.Timestamp, message.IsKeyframe, Now));
        }
    }

    private void Tick(RecordingRun active)
    {
        lock (gate)
        {
            if (!active.Accepting || active.TickQueued) return;
            active.TickQueued = true;
            Enqueue(active, new(null, [], 0, false, Now));
        }
    }

    private void Enqueue(RecordingRun active, RecordingPacket packet)
    {
        if (active.Queue.Reader.Count >= QueueEntries)
        {
            CloseInput(active, "Recording stopped because storage could not keep up with the stream.");
            return;
        }
        active.BufferedBytes += packet.Payload.Length;
        active.Queue.Writer.TryWrite(packet);
    }

    private void CloseInput(RecordingRun active, string? reason = null)
    {
        if (!active.Accepting) return;
        active.Accepting = false;
        active.Stopped = Now;
        active.Reason = reason;
        active.Timer?.Dispose();
        active.Abort.CancelAfter(TimeSpan.FromSeconds(20));
        active.Queue.Writer.TryWrite(new(null, [], 0, false, active.Stopped));
        active.Queue.Writer.TryComplete();
        state = state with { Phase = ViewerRecordingPhase.Saving, CountdownSeconds = 0 };
    }

    internal Task StopAsync()
    {
        Task work;
        lock (gate)
        {
            if (run is not { } active) return Task.CompletedTask;
            CloseInput(active);
            work = active.Work;
        }
        Changed?.Invoke();
        return work;
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate) disposed = true;
        await StopAsync().ConfigureAwait(false);
    }

    private void Update(RecordingRun active, ViewerRecordingStatus status)
    {
        lock (gate)
        {
            if (run != active) return;
            state = !active.Accepting && status.IsActive ? status with { Phase = ViewerRecordingPhase.Saving } : status;
        }
        Changed?.Invoke();
    }

    private static long? AvailableBytes(string path)
    {
        try { return new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private sealed record RecordingPacket(MessageKind? Kind, byte[] Payload, double Stamp, bool Key,
        double Arrival, bool Reset = false);

    private sealed class RecordingRun(string directory, bool sound, double start)
    {
        internal readonly string Directory = directory;
        internal readonly bool Sound = sound;
        internal readonly double Start = start;
        internal readonly Channel<RecordingPacket> Queue = Channel.CreateUnbounded<RecordingPacket>(
            new UnboundedChannelOptions { SingleReader = false, AllowSynchronousContinuations = false });
        internal readonly CancellationTokenSource Abort = new();
        internal ITimer? Timer;
        internal int BufferedBytes;
        internal bool TickQueued;
        internal bool Accepting = true;
        internal double Stopped;
        internal string? Reason;
        internal Task Work = Task.CompletedTask;
    }
}
