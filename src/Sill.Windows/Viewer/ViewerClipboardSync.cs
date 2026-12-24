using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Sill.Windows.Desktop;
using Sill.Windows.Protocol;

namespace Sill.Windows.Viewer;

internal interface IViewerClipboard : IClipboardAccess { }

internal sealed class WindowsViewerClipboard(nint ownerWindow) : IViewerClipboard
{
    public uint SequenceNumber => DesktopClipboard.SequenceNumber;
    public bool TryRead(out string? text) => DesktopClipboard.TryRead(out text);
    public bool TryWrite(string text) => DesktopClipboard.TryWrite(text, ownerWindow);
    public bool TryReadImage(out byte[]? image) => DesktopClipboard.TryReadImage(out image);
    public bool TryWriteImage(byte[] image) => DesktopClipboard.TryWriteImage(image, ownerWindow);
    public bool TryWriteImage(byte[] image, byte[] dib) => DesktopClipboard.TryWritePreparedImage(image, dib, ownerWindow);
}

// One queue preserves input order while a paste waits for its clipboard receipt.
// Tests supply an in-memory clipboard and a wire sender; this class never opens a window.
internal sealed class ViewerClipboardSync : IAsyncDisposable
{
    private sealed record Options(bool Enabled, bool Available, bool CanControl, long Generation,
        bool ImagesRequested = false, bool Away = false, bool HostImages = true)
    {
        internal bool Images => ImagesRequested && HostImages;
    }
    private sealed record Work(WireMessage? Message = null, string? RemoteText = null, long Generation = 0,
        TaskCompletionSource? Completion = null, byte[]? RemoteImage = null);
    private sealed record Transfer(uint Sequence, string Fingerprint, Task<bool> Receipt);
    private readonly IViewerClipboard clipboard;
    private readonly Func<WireMessage, bool> send;
    private readonly Action<string> report;
    private readonly TimeSpan receiptTimeout, settleDelay;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Channel<Work> queue = Channel.CreateBounded<Work>(new BoundedChannelOptions(512)
        { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> receipts = new();
    private readonly Queue<long> arrivals = new();
    private Options options = new(false, false, false, 0);
    private readonly Task worker;
    private bool subscribed;
    private bool subscribedImages, subscribedAway;
    private uint observedSequence;
    private uint? remoteSequence;
    private string? remoteFingerprint;
    private Transfer? transfer;
    private bool suppressPasteRelease;
    private long lastFailureReport;
    private long nextPoll;
    private long queuedImageBytes;

    internal ViewerClipboardSync(IViewerClipboard clipboard, Func<WireMessage, bool> send, Action<string> report,
        TimeSpan? receiptTimeout = null, TimeSpan? settleDelay = null)
    {
        this.clipboard = clipboard; this.send = send; this.report = report;
        this.receiptTimeout = receiptTimeout ?? TimeSpan.FromSeconds(4);
        this.settleDelay = settleDelay ?? TimeSpan.FromMilliseconds(50);
        worker = Task.Run(RunAsync);
    }

    internal void Configure(bool enabled, bool available, bool canControl, bool images = false, bool away = false)
        => UpdateOptions(before => before with { Enabled = enabled, Available = available, CanControl = canControl, ImagesRequested = images, Away = away });

    internal void SetHostAvailable(bool available, bool images = false)
        => UpdateOptions(before => before with { Available = available, HostImages = images });

    private void UpdateOptions(Func<Options, Options> change)
    {
        Options updated;
        while (true)
        {
            var before = Volatile.Read(ref options);
            updated = change(before);
            if (before == updated) return;
            updated = updated with { Generation = before.Generation + 1 };
            if (ReferenceEquals(Interlocked.CompareExchange(ref options, updated, before), before)) break;
        }
        foreach (var receipt in receipts.Values) receipt.TrySetResult(false);
        // The worker also checks options before every operation, so a full queue cannot delay an opt-out.
        queue.Writer.TryWrite(new(Generation: updated.Generation));
    }

    internal bool TryQueue(WireMessage message, bool mayDrop = false)
    {
        if (lifetime.IsCancellationRequested || message.Payload.Length > (message.Kind == MessageKind.Clipboard ? Wire.MaxClipboardPayload : Wire.MaxClientPayload)) return false;
        bool queued = queue.Writer.TryWrite(new(message, Generation: Volatile.Read(ref options).Generation));
        if (!queued && !mayDrop) Report("The session input queue is full. Reconnect to continue.");
        return queued;
    }

    internal void Receive(string text)
    {
        var current = Volatile.Read(ref options);
        if (!current.Enabled || !current.Available || !ValidText(text)) return;
        if (!queue.Writer.TryWrite(new(RemoteText: text, Generation: current.Generation)))
            Report("Clipboard sharing is busy. Copy the content again.");
    }

    internal void Receive(byte[] image)
    {
        var current = Volatile.Read(ref options);
        if (!current.Enabled || !current.Available || !current.Images || !ClipboardImage.IsImage(image)) return;
        if (Interlocked.Add(ref queuedImageBytes, image.Length) > ClipboardImage.MaxBytes * 2L)
        {
            Interlocked.Add(ref queuedImageBytes, -image.Length);
            return;
        }
        if (!queue.Writer.TryWrite(new(Generation: current.Generation, RemoteImage: image)))
        {
            Interlocked.Add(ref queuedImageBytes, -image.Length);
            Report("Clipboard sharing is busy. Copy the image again.");
        }
    }

    internal void ReceivePong(byte[] payload)
    {
        if (payload.Length == 16 && receipts.TryRemove(Convert.ToHexString(payload), out var receipt))
            receipt.TrySetResult(true);
    }

    internal Task FlushAsync()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.Writer.TryWrite(new(Generation: Volatile.Read(ref options).Generation, Completion: completion)))
            completion.TrySetCanceled();
        return completion.Task;
    }

    private async Task RunAsync()
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                await UpdateSubscriptionAsync();
                await PollIfDueAsync();
                using var interval = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                interval.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(1, nextPoll - Environment.TickCount64)));
                bool available;
                try { available = await queue.Reader.WaitToReadAsync(interval.Token); }
                catch (OperationCanceledException) when (!lifetime.IsCancellationRequested)
                {
                    continue;
                }
                if (!available) break;
                while (queue.Reader.TryRead(out var work))
                {
                    await UpdateSubscriptionAsync();
                    try
                    {
                        if (work.RemoteText is { } text)
                            await WriteRemoteAsync(text, null, work.Generation);
                        else if (work.RemoteImage is { } image)
                        {
                            Interlocked.Add(ref queuedImageBytes, -image.Length);
                            await WriteRemoteAsync(null, image, work.Generation);
                        }
                        else if (work.Message is { } message)
                            await SendCommandAsync(message, work.Generation);
                        else if (work.Completion is not null)
                            await SendLocalAsync(false);
                        work.Completion?.TrySetResult();
                        await PollIfDueAsync();
                    }
                    catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                    {
                        work.Completion?.TrySetCanceled();
                        throw;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Report("Clipboard sharing stopped. Reconnect to try again.");
        }
        finally
        {
            if (subscribed) send(ViewerCommands.Clipboard(stop: true));
            foreach (var receipt in receipts.Values) receipt.TrySetResult(false);
            receipts.Clear();
            while (queue.Reader.TryRead(out var work)) work.Completion?.TrySetCanceled();
        }
    }

    private async ValueTask PollIfDueAsync()
    {
        long now = Environment.TickCount64;
        if (now < nextPoll) return;
        nextPoll = now + 250;
        await SendLocalAsync(false);
    }

    private async ValueTask UpdateSubscriptionAsync()
    {
        var current = Volatile.Read(ref options);
        bool wanted = current.Enabled && current.Available;
        if (wanted == subscribed && (!wanted || subscribedImages == current.Images && subscribedAway == current.Away)) return;
        if (wanted)
        {
            observedSequence = clipboard.SequenceNumber;
            remoteSequence = null; remoteFingerprint = null; transfer = null;
            await RateLimitAsync();
            if (Volatile.Read(ref options).Generation != current.Generation) return;
            subscribed = Send(ViewerCommands.Clipboard(accepts: current.Images ? 2 : null));
            subscribedImages = current.Images; subscribedAway = current.Away;
        }
        else
        {
            Send(ViewerCommands.Clipboard(stop: true));
            subscribed = false; remoteSequence = null; remoteFingerprint = null; transfer = null;
        }
    }

    private async ValueTask WriteRemoteAsync(string? text, byte[]? image, long generation)
    {
        var current = Volatile.Read(ref options);
        if (!subscribed || !current.Enabled || !current.Available || generation != current.Generation) return;
        if (image is not null && !current.Images) return;
        string fingerprint = Fingerprint(text, image);
        uint before = clipboard.SequenceNumber;
        if (transfer is { } sent && sent.Sequence == before && sent.Fingerprint == fingerprint) return;
        if (remoteSequence == before && remoteFingerprint == fingerprint) return;
        byte[]? dib = null;
        if (image is not null && !ClipboardImage.TryToDib(image, out dib)) return;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            current = Volatile.Read(ref options);
            if (generation != current.Generation || !current.Enabled || !current.Available || clipboard.SequenceNumber != before) return;
            if (image is not null ? clipboard.TryWriteImage(image, dib!) : clipboard.TryWrite(text!))
            {
                observedSequence = clipboard.SequenceNumber;
                remoteSequence = observedSequence;
                remoteFingerprint = fingerprint;
                transfer = null;
                return;
            }
            if (attempt < 2) await Task.Delay(TimeSpan.FromMilliseconds(50), lifetime.Token);
        }
        Report("Windows clipboard is busy. Copy the host content again.");
    }

    private async ValueTask SendCommandAsync(WireMessage message, long generation)
    {
        var key = Key(message);
        var initial = Volatile.Read(ref options);
        if (message.Kind == MessageKind.Input && generation != initial.Generation && !IsRelease(message, key)) return;
        if (key is { HidUsage: 25, Down: false } && suppressPasteRelease)
        {
            suppressPasteRelease = false;
            return;
        }
        if (key is { HidUsage: 25, Down: true, Modifiers: { } modifiers } && (modifiers & 0x100000) != 0)
        {
            var current = Volatile.Read(ref options);
            if (current.Enabled && current.Available)
            {
                bool ready = current.CanControl && generation == current.Generation && await SendLocalAsync(true);
                current = Volatile.Read(ref options);
                if (!ready || generation != current.Generation || !current.CanControl || !current.Available || !current.Enabled)
                {
                    suppressPasteRelease = true;
                    Report("The clipboard did not reach the host. Copy the content again, then paste.");
                    return;
                }
            }
        }
        Send(message);
    }

    private async ValueTask<bool> SendLocalAsync(bool paste)
    {
        var current = Volatile.Read(ref options);
        if (!subscribed || !current.Enabled || !current.Available || !current.CanControl) return !paste;
        uint sequence = clipboard.SequenceNumber;
        if (transfer is { } pending && pending.Sequence != sequence && !pending.Receipt.IsCompleted)
        {
            if (!paste) return false;
            await pending.Receipt;
            if (Volatile.Read(ref options).Generation != current.Generation) return false;
        }
        if (remoteSequence == sequence) return true;
        if (!paste && observedSequence == sequence) return true;
        if (transfer is { } earlier && earlier.Sequence == sequence)
        {
            if (!paste) return true;
            if (!earlier.Receipt.IsCompleted || await earlier.Receipt)
                return await AwaitTransferAsync(earlier, current.Generation);
            transfer = null;
        }
        byte[]? image = null;
        string? text = null;
        if (current.Images && clipboard.TryReadImage(out var copiedImage) && copiedImage is not null)
            image = ClipboardImage.Fit(copiedImage, current.Away ? ClipboardImage.AwayBytes : ClipboardImage.MaxBytes);
        if (image is null && (!clipboard.TryRead(out text) || !ValidText(text)))
        {
            if (paste) Report("The Windows clipboard has no shareable text or image, or another app is using it.");
            return false;
        }
        if (clipboard.SequenceNumber != sequence) return false;
        await RateLimitAsync();
        if (Volatile.Read(ref options).Generation != current.Generation) return false;
        var nonce = RandomNumberGenerator.GetBytes(16);
        var acknowledgment = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string id = Convert.ToHexString(nonce);
        receipts[id] = acknowledgment;
        bool imageTransfer = image is not null;
        bool Allowed()
        {
            var active = Volatile.Read(ref options);
            return !lifetime.IsCancellationRequested && active.Generation == current.Generation && active.Enabled &&
                active.Available && active.CanControl && (!imageTransfer || active.Images);
        }
        var command = ViewerCommands.Clipboard(text, image: image) with { CanSend = Allowed };
        var receipt = ReceiptAsync(id, acknowledgment, command.Payload.Length);
        var sent = new Transfer(sequence, Fingerprint(text, image), receipt);
        if (!Send(command) || !Send(new(MessageKind.Ping, 0, false, nonce) { CanSend = Allowed }))
        {
            acknowledgment.TrySetResult(false);
            return false;
        }
        transfer = sent;
        observedSequence = sequence;
        remoteSequence = null; remoteFingerprint = null;
        return !paste || await AwaitTransferAsync(sent, current.Generation);
    }

    private async ValueTask<bool> AwaitTransferAsync(Transfer sent, long generation)
    {
        if (!await sent.Receipt) return false;
        // Older generation-1 hosts can acknowledge network consumption before their pasteboard write finishes.
        if (settleDelay > TimeSpan.Zero) await Task.Delay(settleDelay, lifetime.Token);
        return Volatile.Read(ref options).Generation == generation && clipboard.SequenceNumber == sent.Sequence;
    }

    private async Task<bool> ReceiptAsync(string id, TaskCompletionSource<bool> acknowledgment, int bytes)
    {
        try { return await acknowledgment.Task.WaitAsync(receiptTimeout + TimeSpan.FromSeconds(bytes / 250000d), lifetime.Token); }
        catch (TimeoutException) { Report("Clipboard content was not acknowledged by the host. Copy it again to retry."); return false; }
        catch (OperationCanceledException) { return false; }
        finally { receipts.TryRemove(id, out _); }
    }

    private async ValueTask RateLimitAsync()
    {
        long now = Environment.TickCount64;
        while (arrivals.TryPeek(out var first) && now - first >= 1000) arrivals.Dequeue();
        if (arrivals.Count >= 4)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, 1001 - (now - arrivals.Peek()))), lifetime.Token);
            now = Environment.TickCount64;
            while (arrivals.TryPeek(out var oldest) && now - oldest >= 1000) arrivals.Dequeue();
        }
        arrivals.Enqueue(now);
    }

    private bool Send(WireMessage message)
    {
        if (send(message)) return true;
        Report("The session could not send clipboard or input data. Reconnect to continue.");
        lifetime.Cancel();
        return false;
    }
    private void Report(string message)
    {
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref lastFailureReport) < 1000) return;
        Interlocked.Exchange(ref lastFailureReport, now);
        report(message);
    }
    private static InputKey? Key(WireMessage message)
    {
        if (message.Kind != MessageKind.Input) return null;
        var root = Wire.Decode<JsonElement>(message.Payload);
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("key", out var key) ? Wire.Decode<InputKey>(key) : null;
    }
    private static bool IsRelease(WireMessage message, InputKey? key)
    {
        if (key?.Down == false) return true;
        var root = Wire.Decode<JsonElement>(message.Payload);
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("pointer", out var pointer) &&
            Wire.Decode<InputPointer>(pointer)?._0 is "leftUp" or "rightUp";
    }
    private static string Fingerprint(string? text, byte[]? image) => image is not null
        ? "image:" + Convert.ToHexString(SHA256.HashData(image)) : "text:" + text;

    internal static bool ValidText(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Contains('\0') || Encoding.UTF8.GetByteCount(text) > 256 * 1024) return false;
        return Wire.Encode(new { text }).Length <= Wire.MaxClientPayload;
    }

    public async ValueTask DisposeAsync()
    {
        Volatile.Write(ref options, new(false, false, false, Volatile.Read(ref options).Generation + 1));
        await lifetime.CancelAsync();
        queue.Writer.TryComplete();
        await worker;
        lifetime.Dispose();
    }
}
