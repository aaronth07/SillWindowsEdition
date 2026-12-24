using System.Security.Cryptography;
using System.Threading.Channels;
using Sill.Windows.Files;
using Sill.Windows.Protocol;

namespace Sill.Windows.Viewer;

// A file exchange belongs to one authenticated connection. Slow storage runs outside the video receive loop.
internal sealed class ViewerFileSession : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly Channel<WireMessage> incoming = Channel.CreateBounded<WireMessage>(new BoundedChannelOptions(12)
        { SingleWriter = true, SingleReader = true });
    private readonly CancellationTokenSource lifetime;
    private readonly FileTransferSender sender;
    private readonly FileTransferReceiver receiver;
    private readonly Func<WireMessage, CancellationToken, ValueTask> write;
    private readonly Task worker;
    private RemoteCatalog? catalog;
    private bool paired;
    private long generation;
    private PendingPick? pendingPick;

    private sealed record PendingPick(uint Id, CancellationTokenSource Deadline, TaskCompletionSource<IReadOnlyList<string>> Result)
    {
        internal bool Accepted { get; set; }
    }
    internal ViewerFileSession(string destination, Func<WireMessage, CancellationToken, ValueTask> write,
        Func<FileTransferControl, CancellationToken, Task<bool>> confirm, Action<IReadOnlyList<string>> received,
        CancellationToken ct, Action<ulong, ulong>? progress = null, Action<ulong, ulong>? receiveProgress = null,
        Action<string>? receiveStopped = null)
    {
        this.write = write;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        sender = new(SendCheckedAsync, progress);
        receiver = new(destination, SendCheckedAsync, (offer, token) =>
        {
            lock (gate)
                if (pendingPick is { Accepted: false } pick && offer.Asked == true && pick.Id == offer.Transfer &&
                    !pick.Deadline.IsCancellationRequested)
                {
                    pick.Accepted = true;
                    pick.Deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                    return Task.FromResult(true);
                }
            return confirm(offer, token);
        }, (id, paths) =>
        {
            lock (gate)
                if (pendingPick is { Accepted: true } pick && pick.Id == id) pick.Result.TrySetResult(paths);
            received(paths);
        }, () => Allowed(1), (id, reason) => { FinishPick(id, reason); receiveStopped?.Invoke(reason); }, received, receiveProgress);
        worker = ProcessAsync();
    }

    internal bool Allowed(int version)
    {
        lock (gate) return !lifetime.IsCancellationRequested && paired && catalog is { Locked: not true, OffConsole: not true }
            && catalog.Files >= version;
    }
    internal long Generation => Interlocked.Read(ref generation);

    internal async Task UpdateCatalogAsync(RemoteCatalog next)
    {
        bool reset;
        lock (gate)
        {
            reset = catalog is { } previous && (previous.Files != next.Files || previous.FilesDrag != next.FilesDrag || previous.Locked != next.Locked ||
                previous.OffConsole != next.OffConsole || SourceChoice.Parse(previous.Active) != SourceChoice.Parse(next.Active));
            catalog = next;
            if (reset) generation++;
        }
        if (reset) await StopAsync().ConfigureAwait(false);
    }

    internal async Task UpdatePairingAsync(bool active)
    {
        lock (gate) { if (active == paired) return; paired = active; generation++; }
        if (!active) await StopAsync().ConfigureAwait(false);
    }

    private ValueTask SendCheckedAsync(WireMessage message, CancellationToken ct)
    {
        long version;
        lock (gate) version = generation;
        if (!Allowed(1)) throw new OperationCanceledException("File sharing is unavailable.", ct);
        return write(message with { CanSend = () => Interlocked.Read(ref generation) == version && Allowed(1) }, ct);
    }

    internal Task<FileTransferControl> SendFilesAsync(IReadOnlyList<string> paths, TransferPoint? point,
        uint? window, CancellationToken ct)
    {
        if (!Allowed(1)) throw new InvalidOperationException("File sharing is unavailable on this host.");
        return sender.SendAsync(paths, point, ct, dropWindowID: window);
    }

    internal async Task<IReadOnlyList<string>> GetFilesAsync(TransferDragPoint? from, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        PendingPick pick;
        lock (gate)
        {
            if (from == null ? !Allowed(2) : !Allowed(1) || catalog?.FilesDrag is not >= 1)
                throw new InvalidOperationException("The host cannot send files from this window.");
            if (pendingPick != null) throw new InvalidOperationException("Another request for files is in progress.");
            if (from != null && (catalog is null || SourceChoice.Parse(catalog.Active) is not { Kind: SourceKind.Window } active ||
                active.Id != from.WindowID)) throw new InvalidOperationException("The selected window changed.");
            pick = new(BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4)), timeout, new(TaskCreationOptions.RunContinuationsAsynchronously));
            pendingPick = pick;
            timeout.CancelAfter(TimeSpan.FromSeconds(from == null ? 210 : 60));
        }
        try
        {
            await SendCheckedAsync(FileTransferCodec.Control(new("pick", pick.Id, DragFrom: from)), timeout.Token);
            // The host's Open panel expires in three minutes. Once accepted, the receiver owns the stall timeout.
            using var wait = timeout.Token.Register(() => pick.Result.TrySetCanceled(timeout.Token));
            try { return await pick.Result.Task.ConfigureAwait(false); }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested && !lifetime.IsCancellationRequested)
            { throw new IOException("The host did not answer the file request in time."); }
        }
        finally
        {
            lock (gate) if (pendingPick == pick) pendingPick = null;
            if (pick.Accepted && timeout.IsCancellationRequested && !lifetime.IsCancellationRequested)
                await receiver.StopAsync("cancelled", Allowed(1), lifetime.Token).ConfigureAwait(false);
            if (!pick.Result.Task.IsCompletedSuccessfully && Allowed(1))
            {
                try { await SendCheckedAsync(FileTransferCodec.Control(new("cancel", pick.Id, Reason: "cancelled")), lifetime.Token); }
                catch (Exception error) when (error is OperationCanceledException or ChannelClosedException) { }
            }
        }
    }

    private void FinishPick(uint id, string reason)
    {
        lock (gate)
            if (pendingPick?.Id == id) pendingPick.Result.TrySetException(new IOException(reason switch
            {
                "nothingChosen" or "cancelled" or "declined" => "No files were selected.",
                "off" => "File sharing is turned off on the host.",
                "locked" => "The host is locked.",
                _ => "The file transfer stopped."
            }));
    }

    internal async ValueTask ReceiveAsync(WireMessage message, CancellationToken ct)
    {
        if (!Allowed(1)) return;
        if (message.Kind == MessageKind.FileTransfer && FileTransferCodec.DecodeControl(message.Payload) is { } control)
        {
            if (sender.HandleControl(control)) return;
            if (control.Op == "cancel" && control.Transfer is { } id) FinishPick(id, control.Reason ?? "");
        }
        long version = Interlocked.Read(ref generation);
        await incoming.Writer.WriteAsync(message with { CanSend = () => Interlocked.Read(ref generation) == version && Allowed(1) }, ct);
    }

    private async Task ProcessAsync()
    {
        try
        {
            await foreach (var message in incoming.Reader.ReadAllAsync(lifetime.Token).ConfigureAwait(false))
            {
                if (message.CanSend?.Invoke() != true) continue;
                try
                {
                    if (message.Kind == MessageKind.FileTransfer && FileTransferCodec.DecodeControl(message.Payload) is { } control)
                        await receiver.HandleControlAsync(control, lifetime.Token).ConfigureAwait(false);
                    else if (message.Kind == MessageKind.FileChunk && FileTransferCodec.DecodeChunk(message.Payload) is { } chunk)
                        await receiver.HandleChunkAsync(chunk, lifetime.Token).ConfigureAwait(false);
                    else if (message.Kind == MessageKind.FileChunk)
                        await receiver.StopAsync("damaged", true, lifetime.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!lifetime.IsCancellationRequested)
                {
                    // Revoking sharing also revokes queued replies. The next authorized offer uses the same worker.
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (ChannelClosedException) { }
        finally { incoming.Writer.TryComplete(); }
    }

    internal async Task StopAsync()
    {
        lock (gate) pendingPick?.Result.TrySetCanceled();
        await sender.CancelAsync().ConfigureAwait(false);
        await receiver.StopAsync("cancelled", Allowed(1), lifetime.Token).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate) { paired = false; generation++; pendingPick?.Result.TrySetCanceled(); }
        await lifetime.CancelAsync();
        incoming.Writer.TryComplete();
        try { await worker.ConfigureAwait(false); }
        finally
        {
            await sender.DisposeAsync();
            await receiver.DisposeAsync();
            lifetime.Dispose();
        }
    }
}
