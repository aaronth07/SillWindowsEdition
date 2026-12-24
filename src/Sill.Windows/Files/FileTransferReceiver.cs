using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Sill.Windows.Protocol;

namespace Sill.Windows.Files;

// One incoming transfer per connection. Transport access is serialized by the caller's send queue.
internal sealed class FileTransferReceiver : IAsyncDisposable
{
    private readonly string destination;
    private readonly Func<WireMessage, CancellationToken, ValueTask> send;
    private readonly Func<FileTransferControl, CancellationToken, Task<bool>> decideOffer;
    private readonly Action<uint, IReadOnlyList<string>> completed;
    private readonly Action<uint, string>? stopped;
    private readonly Action<IReadOnlyList<string>>? partialCompleted;
    private readonly Action<ulong, ulong>? reportProgress;
    private readonly Func<bool> allowed;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? decision;
    private FileTransferControl? offer;
    private TransferFile[] files = [];
    private int current;
    private FileStream? stream;
    private IncrementalHash? hash;
    private string? partial;
    private ulong written;
    private readonly List<string> kept = [];
    private readonly Queue<long> offers = new();
    private long progress;
    private long lastReport;
    private ulong batchWritten, batchSize;
    private bool disposed;

    internal FileTransferReceiver(string destination, Func<WireMessage, CancellationToken, ValueTask> send,
        Func<FileTransferControl, CancellationToken, Task<bool>> decideOffer,
        Action<uint, IReadOnlyList<string>> completed, Func<bool> allowed, Action<uint, string>? stopped = null,
        Action<IReadOnlyList<string>>? partialCompleted = null, Action<ulong, ulong>? reportProgress = null)
    {
        this.destination = Path.GetFullPath(destination);
        this.send = send;
        this.decideOffer = decideOffer;
        this.completed = completed;
        this.allowed = allowed;
        this.stopped = stopped;
        this.partialCompleted = partialCompleted;
        this.reportProgress = reportProgress;
    }

    internal async Task HandleControlAsync(FileTransferControl control, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (disposed) return;
            if (control.Op == "offer") { await OfferAsync(control, ct).ConfigureAwait(false); return; }
            if (offer?.Transfer != control.Transfer || control.Transfer is null) return;
            if (control.Op == "cancel") { uint id = control.Transfer.Value; PublishPartial(); Cleanup(); stopped?.Invoke(id, "cancelled"); return; }
            if (control.Op != "end" || decision is not null) return;
            if (!allowed()) { await StopLockedAsync("locked", true, ct).ConfigureAwait(false); return; }
            if (stream is null || current >= files.Length || control.File != files[current].Id || written != files[current].Size ||
                !ValidHash(control.Sha256)) { await StopLockedAsync("damaged", true, ct).ConfigureAwait(false); return; }
            try
            {
                var digest = Convert.ToBase64String(hash!.GetHashAndReset()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(digest), Encoding.ASCII.GetBytes(control.Sha256!)))
                { await StopLockedAsync("damaged", true, ct).ConfigureAwait(false); return; }
                await stream.FlushAsync(ct).ConfigureAwait(false);
                stream.Dispose(); stream = null; hash.Dispose(); hash = null;
                // Mark remote content before making it available under its final name.
                await File.WriteAllTextAsync(partial + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", ct).ConfigureAwait(false);
                if (!allowed()) { await StopLockedAsync("locked", true, ct).ConfigureAwait(false); return; }
                File.SetAttributes(partial!, FileAttributes.Normal);
                string final = Place(partial!, files[current].Name);
                partial = null;
                kept.Add(final);
                current++;
                progress = Environment.TickCount64;
                if (current < files.Length) OpenPartial();
                else
                {
                    var paths = kept.ToArray();
                    uint id = offer!.Transfer!.Value;
                    await send(FileTransferCodec.Control(new("done", Transfer: offer!.Transfer,
                        Kept: paths.Select(Path.GetFileName).ToArray()!, Place: "Sill")), ct).ConfigureAwait(false);
                    Cleanup();
                    completed(id, Array.AsReadOnly(paths));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            { await StopLockedAsync("cantSave", true, ct).ConfigureAwait(false); }
        }
        finally { gate.Release(); }
    }

    internal async Task HandleChunkAsync(TransferChunk chunk, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (disposed || offer is null || decision is not null) return;
            if (!allowed()) { await StopLockedAsync("locked", true, ct).ConfigureAwait(false); return; }
            if (stream is null || current >= files.Length || chunk.Id != files[current].Id || chunk.Total != files[current].Size ||
                chunk.Offset != written || chunk.Bytes.Length is < 1 or > FileTransferCodec.MaxChunkBytes ||
                (ulong)chunk.Bytes.Length > files[current].Size - written)
            { await StopLockedAsync("damaged", true, ct).ConfigureAwait(false); return; }
            try
            {
                await stream.WriteAsync(chunk.Bytes, ct).ConfigureAwait(false);
                hash!.AppendData(chunk.Bytes.Span);
                written += (ulong)chunk.Bytes.Length;
                batchWritten += (ulong)chunk.Bytes.Length;
                progress = Environment.TickCount64;
                if (progress - lastReport >= 250 || batchWritten == batchSize)
                {
                    lastReport = progress;
                    reportProgress?.Invoke(batchWritten, batchSize);
                }
                await send(FileTransferCodec.Control(new("ack", Transfer: offer.Transfer, File: chunk.Id, Offset: written)), ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { await StopLockedAsync("cantSave", true, ct).ConfigureAwait(false); }
        }
        finally { gate.Release(); }
    }

    private async Task OfferAsync(FileTransferControl incoming, CancellationToken ct)
    {
        if (incoming.Transfer is not uint id) return;
        long now = Environment.TickCount64;
        while (offers.TryPeek(out long at) && now - at >= 1000) offers.Dequeue();
        string? reason = !allowed() ? "off" : offers.Count >= 2 ? "rate" : offer is not null ? "busy" : null;
        if (offers.Count < 2) offers.Enqueue(now);
        var proposed = incoming.Files;
        if (reason is null && (proposed is null || proposed.Length == 0 || proposed.Any(f => f is null || f.Name is null) ||
            proposed.Select(f => f.Id).Distinct().Count() != proposed.Length)) reason = "damaged";
        if (reason is null && proposed!.Length > FileTransferCodec.MaxFiles) reason = "tooMany";
        ulong total = 0;
        if (reason is null)
            foreach (var file in proposed!)
                if (file.Size > FileTransferCodec.MaxTransferBytes - total) { reason = "tooBig"; break; }
                else total += file.Size;
        if (reason is not null)
        {
            await send(FileTransferCodec.Control(new("answer", Transfer: id, Accept: false, Reason: reason)), ct).ConfigureAwait(false);
            return;
        }
        files = proposed!.Select(f => f with { Name = SafeName(f.Name) }).ToArray();
        offer = incoming; current = 0; kept.Clear(); progress = now;
        decision = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        decision.CancelAfter(TimeSpan.FromSeconds(60));
        _ = DecideAsync(id, incoming with { Files = files.ToArray(), Drop = incoming.Drop?.IsValid == true ? incoming.Drop : null }, decision);
    }

    private async Task DecideAsync(uint id, FileTransferControl proposed, CancellationTokenSource pending)
    {
        bool accepted = false;
        try { accepted = await decideOffer(proposed, pending.Token).WaitAsync(pending.Token).ConfigureAwait(false); }
        catch (Exception) { }
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed || !ReferenceEquals(decision, pending) || offer?.Transfer != id) return;
            bool expired = pending.IsCancellationRequested;
            decision.Dispose(); decision = null;
            if (!accepted || expired || !allowed())
            {
                await send(FileTransferCodec.Control(new("answer", Transfer: id, Accept: false,
                    Reason: expired ? "noAnswer" : !allowed() ? "off" : "declined")), lifetime.Token).ConfigureAwait(false);
                string why = expired ? "noAnswer" : !allowed() ? "off" : "declined";
                Cleanup(); stopped?.Invoke(id, why); return;
            }
            try
            {
                Directory.CreateDirectory(destination);
                EnsureDestination();
                var drive = new DriveInfo(Path.GetPathRoot(destination)!);
                ulong bytes = files.Aggregate(0UL, (sum, file) => sum + file.Size);
                if (drive.IsReady && (ulong)drive.AvailableFreeSpace < bytes + 2_000_000_000UL)
                {
                    await send(FileTransferCodec.Control(new("answer", Transfer: id, Accept: false, Reason: "noRoom")), lifetime.Token).ConfigureAwait(false);
                    Cleanup(); stopped?.Invoke(id, "noRoom"); return;
                }
                OpenPartial(); progress = Environment.TickCount64;
                await send(FileTransferCodec.Control(new("answer", Transfer: id, Accept: true)), lifetime.Token).ConfigureAwait(false);
                batchSize = bytes; batchWritten = 0; lastReport = progress;
                reportProgress?.Invoke(0, bytes);
                _ = WatchAsync(offer!);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                await send(FileTransferCodec.Control(new("answer", Transfer: id, Accept: false, Reason: "cantSave")), lifetime.Token).ConfigureAwait(false);
                Cleanup(); stopped?.Invoke(id, "cantSave");
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException) { Cleanup(); }
        finally { gate.Release(); }
    }

    private async Task WatchAsync(FileTransferControl watched)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), lifetime.Token).ConfigureAwait(false);
                await gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
                try
                {
                    if (!ReferenceEquals(offer, watched) || decision is not null) return;
                    if (Environment.TickCount64 - progress >= 30000) { await StopLockedAsync("stalled", true, lifetime.Token).ConfigureAwait(false); return; }
                }
                finally { gate.Release(); }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException) { }
    }

    private void OpenPartial()
    {
        EnsureDestination();
        partial = Path.Combine(destination, ".sill-" + Guid.NewGuid().ToString("N") + ".part");
        stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
        File.SetAttributes(partial, File.GetAttributes(partial) | FileAttributes.Hidden | FileAttributes.Temporary);
        hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); written = 0;
    }

    private string Place(string staging, string name)
    {
        EnsureDestination();
        string ext = Path.GetExtension(name), stem = name[..(name.Length - ext.Length)];
        for (int i = 1; i <= 10000; i++)
        {
            string candidate = Path.Combine(destination, i == 1 ? name : $"{stem} {i}{ext}");
            try { File.Move(staging, candidate, false); return candidate; }
            catch (IOException) when (File.Exists(candidate) || Directory.Exists(candidate)) { }
        }
        throw new IOException("No available filename.");
    }

    private void EnsureDestination()
    {
        var attributes = File.GetAttributes(destination);
        if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Destination is not a regular directory.");
    }

    internal static string SafeName(string name)
    {
        var result = new StringBuilder();
        foreach (var rune in name.Normalize(NormalizationForm.FormC).EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) continue;
            if (rune.IsAscii && "<>:\"/\\|?*".Contains((char)rune.Value)) result.Append('-');
            else result.Append(rune.ToString());
        }
        string cleaned = result.ToString().Trim().TrimEnd('.', ' ');
        if (cleaned.StartsWith('.')) cleaned = "File" + cleaned;
        if (cleaned.Length == 0) cleaned = "File";
        string stem = cleaned.Split('.')[0];
        if (new[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" }.Contains(stem, StringComparer.OrdinalIgnoreCase)) cleaned = "File " + cleaned;
        string extension = Path.GetExtension(cleaned);
        if (Encoding.UTF8.GetByteCount(extension) > 17) extension = "";
        string baseName = extension.Length == 0 ? cleaned : cleaned[..^extension.Length];
        int budget = 200 - Encoding.UTF8.GetByteCount(extension);
        result.Clear();
        foreach (var rune in baseName.EnumerateRunes())
        {
            if (Encoding.UTF8.GetByteCount(result.ToString()) + rune.Utf8SequenceLength > budget) break;
            result.Append(rune.ToString());
        }
        return (result.Length == 0 ? "File" : result.ToString().TrimEnd('.', ' ')) + extension;
    }

    private static bool ValidHash(string? value) => value is { Length: 43 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    internal async Task StopAsync(string reason, bool tellPeer, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try { await StopLockedAsync(reason, tellPeer, ct).ConfigureAwait(false); }
        finally { gate.Release(); }
    }
    private async Task StopLockedAsync(string reason, bool tellPeer, CancellationToken ct)
    {
        uint? id = offer?.Transfer;
        PublishPartial();
        Cleanup();
        if (tellPeer && id is not null) await send(FileTransferCodec.Control(new("cancel", Transfer: id, Reason: reason)), ct).ConfigureAwait(false);
        if (id is uint transfer) stopped?.Invoke(transfer, reason);
    }
    private void PublishPartial()
    {
        if (kept.Count > 0) partialCompleted?.Invoke(Array.AsReadOnly(kept.ToArray()));
        kept.Clear();
    }
    private void Cleanup()
    {
        decision?.Cancel(); decision?.Dispose(); decision = null;
        // A buffered write may first fail on close (for example, after running out
        // of disk space). The partial must still be discarded and the next offer allowed.
        try { stream?.Dispose(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        stream = null; hash?.Dispose(); hash = null;
        if (partial is not null) { try { File.Delete(partial); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        partial = null; offer = null; files = []; kept.Clear(); written = 0;
    }
    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try { if (!disposed) { disposed = true; lifetime.Cancel(); PublishPartial(); Cleanup(); } }
        finally { gate.Release(); }
    }
}
