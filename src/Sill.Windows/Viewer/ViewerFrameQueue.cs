using System.Threading.Channels;
using Sill.Windows.Protocol;

namespace Sill.Windows.Viewer;

// Input, audio and session state must keep moving when the decoder pipe is full.
// One producer owns configuration changes. One consumer writes complete access units.
internal sealed class ViewerFrameQueue(ViewerKeyframeRecovery recovery)
{
    private const int MaxFrames = 32;
    private readonly Queue<WireMessage> pending = new();
    private readonly Channel<bool> ready = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        { SingleReader = true, SingleWriter = true });
    private TaskCompletionSource? idle;
    private int bytes;
    private bool writing, waitingForKeyframe;

    internal void Submit(WireMessage frame)
    {
        lock (pending)
        {
            if (pending.Count >= MaxFrames || bytes > Wire.MaxFramePayload - frame.Payload.Length)
            {
                // Inter frames depend on their predecessors. Never feed a broken chain
                // or accumulate a growing delay while waiting for the decoder to catch up.
                pending.Clear();
                bytes = 0;
                waitingForKeyframe = true;
                recovery.ReportDamage(Environment.TickCount64);
            }
            if (waitingForKeyframe && !frame.IsKeyframe) return;
            waitingForKeyframe = false;
            pending.Enqueue(frame);
            bytes += frame.Payload.Length;
            if (!writing) ready.Writer.TryWrite(true);
        }
    }

    // Discard old queued frames and wait only for the one write already in progress.
    internal Task ResetAsync()
    {
        lock (pending)
        {
            pending.Clear();
            bytes = 0;
            waitingForKeyframe = false;
            return writing ? (idle ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task : Task.CompletedTask;
        }
    }

    internal async Task RunAsync(Func<byte[], bool, CancellationToken, ValueTask<bool?>> write, CancellationToken ct)
    {
        while (true)
        {
            await ready.Reader.ReadAsync(ct).ConfigureAwait(false);
            while (true)
            {
                WireMessage next;
                lock (pending)
                {
                    if (pending.Count == 0) break;
                    next = pending.Dequeue();
                    bytes -= next.Payload.Length;
                    writing = true;
                }
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(TimeSpan.FromSeconds(10));
                    var accepted = await write(next.Payload, next.IsKeyframe, deadline.Token).ConfigureAwait(false);
                    lock (pending)
                    {
                        if (accepted != true || waitingForKeyframe) recovery.ReportDamage(Environment.TickCount64);
                        else if (next.IsKeyframe) recovery.ReportKeyframe();
                    }
                }
                finally
                {
                    lock (pending)
                    {
                        writing = false;
                        idle?.TrySetResult();
                        idle = null;
                    }
                }
            }
        }
    }
}
