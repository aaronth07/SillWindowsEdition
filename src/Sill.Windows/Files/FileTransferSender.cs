using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;
using Sill.Windows.Protocol;

namespace Sill.Windows.Files;

internal sealed class FileTransferSender(Func<WireMessage, CancellationToken, ValueTask> send,
    Action<ulong, ulong>? progress = null, Func<int>? windowBytes = null) : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly uint fileIdBase = RandomId();
    private ulong fileIdCounter;
    private PendingTransfer? pending;
    internal TimeSpan AnswerWait { get; init; } = TimeSpan.FromSeconds(60);
    internal TimeSpan StallWait { get; init; } = TimeSpan.FromSeconds(30);
    internal bool IsSending { get { lock (gate) return pending is not null; } }

    // Routing never blocks a connection's video and input receive loop.
    internal bool HandleControl(FileTransferControl control)
    {
        lock (gate)
        {
            if (pending is not { } active || control.Transfer != active.Id ||
                control.Op is not ("answer" or "ack" or "done" or "cancel")) return false;
            if (!active.Inbox.Writer.TryWrite(control))
                active.Inbox.Writer.TryComplete(new InvalidDataException("Too many file transfer replies arrived."));
            return true;
        }
    }

    internal async Task<FileTransferControl> SendAsync(IReadOnlyList<string> paths, TransferPoint? drop,
        CancellationToken ct, uint? transferId = null, bool asked = false, uint? dropWindowID = null)
    {
        if (paths.Count is < 1 or > FileTransferCodec.MaxFiles) throw new ArgumentException("Choose between 1 and 500 files.", nameof(paths));
        if (drop is { IsValid: false }) throw new ArgumentException("The drop location must be within the streamed picture.", nameof(drop));
        if (AnswerWait <= TimeSpan.Zero || StallWait <= TimeSpan.Zero) throw new InvalidOperationException("File transfer timeouts must be positive.");
        ct.ThrowIfCancellationRequested();
        using var localCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var active = new PendingTransfer(transferId ?? RandomId(), localCancellation);
        lock (gate)
        {
            if (pending is not null) throw new InvalidOperationException("Another file transfer is running.");
            pending = active;
        }
        bool offered = false;
        string failureReason = "cantRead";
        try
        {
            // Opening a large selection, especially from removable storage, can block the UI.
            paths = paths.ToArray();
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            var files = new List<OutgoingFile>(paths.Count);
            ulong total = 0;
            foreach (string path in paths)
            {
                localCancellation.Token.ThrowIfCancellationRequested();
                var info = new FileInfo(Path.GetFullPath(path));
                if (!info.Exists || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new IOException("Choose regular files that are available on this computer.");
                using var handle = File.OpenHandle(info.FullName);
                var identity = FileIdentity.Read(handle);
                ulong size = checked((ulong)RandomAccess.GetLength(handle));
                if (size > FileTransferCodec.MaxTransferBytes - total) throw new IOException("The selected files exceed the 100 GB transfer limit.");
                total += size;
                if (fileIdCounter > uint.MaxValue) throw new IOException("Reconnect before sending more files.");
                uint id = unchecked(fileIdBase + (uint)fileIdCounter++);
                files.Add(new(info.FullName, new(id, info.Name, size), identity));
            }
            await send(FileTransferCodec.Control(new("offer", active.Id, files.Select(file => file.Description).ToArray(),
                drop, asked ? true : null, DropWindowID: dropWindowID)), localCancellation.Token).ConfigureAwait(false);
            offered = true;
            failureReason = "noAnswer";
            var answer = await ReadAsync(active, AnswerWait).ConfigureAwait(false);
            if (answer.Op == "cancel") throw PeerStopped(answer);
            if (answer.Op != "answer" || answer.Accept is null) throw new InvalidDataException("The receiver sent an invalid file transfer answer.");
            if (answer.Accept != true) throw PeerStopped(answer);

            ulong acknowledged = 0;
            ulong sentTotal = 0;
            long lastProgress = Stopwatch.GetTimestamp();
            var positions = new Dictionary<uint, (ulong Start, ulong Size, int Index)>();
            ulong start = 0;
            for (int index = 0; index < files.Count; index++)
            {
                positions.Add(files[index].Description.Id, (start, files[index].Description.Size, index));
                start += files[index].Description.Size;
            }
            progress?.Invoke(acknowledged, total);
            byte[] buffer = new byte[FileTransferCodec.ChunkBytes];
            for (int fileIndex = 0; fileIndex < files.Count; fileIndex++)
            {
                var file = files[fileIndex];
                failureReason = "cantRead";
                var current = new FileInfo(file.Path);
                if (!current.Exists || (current.Attributes & FileAttributes.ReparsePoint) != 0 || (ulong)current.Length != file.Description.Size)
                    throw new IOException("A selected file changed before the transfer started.");
                await using var input = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    buffer.Length, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if ((ulong)input.Length != file.Description.Size || FileIdentity.Read(input.SafeFileHandle) != file.Identity)
                    throw new IOException("A selected file changed before the transfer started.");
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                ulong offset = 0;
                ulong fileStart = positions[file.Description.Id].Start;
                while (offset < file.Description.Size || acknowledged < fileStart + file.Description.Size)
                {
                    // Upstream's shared window leaves room for picture and control messages. A
                    // connection may select its tighter or idle window without exceeding 512 KiB.
                    while (offset < file.Description.Size)
                    {
                        int window = Math.Clamp(windowBytes?.Invoke() ?? 128 * 1024, FileTransferCodec.ChunkBytes, 512 * 1024);
                        int length = (int)Math.Min((ulong)buffer.Length, file.Description.Size - offset);
                        if (sentTotal - acknowledged != 0 && sentTotal - acknowledged + (ulong)length > (ulong)window) break;
                        failureReason = "cantRead";
                        await input.ReadExactlyAsync(buffer.AsMemory(0, length), localCancellation.Token).ConfigureAwait(false);
                        hash.AppendData(buffer, 0, length);
                        await send(FileTransferCodec.Chunk(file.Description.Id, file.Description.Size, offset, buffer.AsSpan(0, length)),
                            localCancellation.Token).ConfigureAwait(false);
                        offset += (ulong)length;
                        sentTotal += (ulong)length;
                    }
                    failureReason = "stalled";
                    var ack = await ReadAsync(active, Remaining()).ConfigureAwait(false);
                    if (ack.Op == "cancel") throw PeerStopped(ack);
                    AcceptAcknowledgement(ack, fileIndex);
                    failureReason = "cantRead";
                }
                if (input.Length != (long)file.Description.Size) throw new IOException("A selected file changed during transfer.");
                string digest = Convert.ToBase64String(hash.GetHashAndReset()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                await send(FileTransferCodec.Control(new("end", active.Id, File: file.Description.Id, Sha256: digest)),
                    localCancellation.Token).ConfigureAwait(false);
            }
            failureReason = "stalled";
            FileTransferControl done;
            while (true)
            {
                done = await ReadAsync(active, Remaining()).ConfigureAwait(false);
                if (done.Op != "ack") break;
                AcceptAcknowledgement(done, files.Count - 1);
            }
            if (done.Op == "cancel") throw PeerStopped(done);
            if (done.Op != "done" || done.Kept?.Length != files.Count)
                throw new InvalidDataException("The receiver did not confirm every transferred file.");
            return done;

            TimeSpan Remaining()
            {
                var remaining = StallWait - Stopwatch.GetElapsedTime(lastProgress);
                if (remaining <= TimeSpan.Zero) throw new IOException("The file transfer timed out waiting for the receiver.");
                return remaining;
            }
            void AcceptAcknowledgement(FileTransferControl ack, int currentFile)
            {
                if (ack.Op != "ack" || ack.File is not { } id || ack.Offset is not { } at ||
                    !positions.TryGetValue(id, out var entry) || entry.Index > currentFile || at > entry.Size ||
                    entry.Start + at < acknowledged || entry.Start + at > sentTotal)
                    throw new InvalidDataException("The receiver acknowledged unexpected file data.");
                ulong next = entry.Start + at;
                if (next == acknowledged) return;
                acknowledged = next;
                lastProgress = Stopwatch.GetTimestamp();
                progress?.Invoke(acknowledged, total);
            }
        }
        catch (Exception error) when (offered)
        {
            if (error is not PeerTransferException)
            {
                string reason = error is OperationCanceledException ? "cancelled" : error is InvalidDataException ? "damaged" : failureReason;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await send(FileTransferCodec.Control(new("cancel", active.Id, Reason: reason)), timeout.Token).ConfigureAwait(false); }
                catch (Exception cancelError) when (cancelError is IOException or OperationCanceledException or ChannelClosedException or ObjectDisposedException) { }
            }
            throw;
        }
        finally
        {
            lock (gate) if (ReferenceEquals(pending, active)) pending = null;
            active.Inbox.Writer.TryComplete();
        }
    }

    private static async Task<FileTransferControl> ReadAsync(PendingTransfer transfer, TimeSpan wait)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(transfer.Cancellation.Token);
        timeout.CancelAfter(wait);
        try { return await transfer.Inbox.Reader.ReadAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException error) when (!transfer.Cancellation.IsCancellationRequested)
        { throw new IOException("The file transfer timed out waiting for the receiver.", error); }
    }

    internal async ValueTask CancelAsync()
    {
        CancellationTokenSource? cancellation;
        lock (gate) cancellation = pending?.Cancellation;
        if (cancellation is not null)
            try { await cancellation.CancelAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
    }

    public ValueTask DisposeAsync() => CancelAsync();
    private static uint RandomId() => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4));
    private static PeerTransferException PeerStopped(FileTransferControl control) =>
        new(control.Reason == "declined" || control.Op == "answer" ? "The receiver declined the files." : "The receiver stopped the file transfer.");
    private sealed class PeerTransferException(string message) : IOException(message);
    private sealed record OutgoingFile(string Path, TransferFile Description, FileIdentity Identity);

    // Compare the open file, not just the name and length. Editors often replace
    // a document while an offer is awaiting consent or another file is in flight.
    private readonly record struct FileIdentity(ulong Volume, ulong Low, ulong High, long Created, long Written, long Changed)
    {
        internal static FileIdentity Read(SafeFileHandle handle)
        {
            const int basicInfo = 0, idInfo = 18;
            if (!GetFileInformationByHandleEx(handle, basicInfo, out BasicInfo info, Marshal.SizeOf<BasicInfo>()) ||
                (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("The selected file is unavailable.");
            if (GetFileInformationByHandleEx(handle, idInfo, out IdInfo id, Marshal.SizeOf<IdInfo>()))
                return new(id.Volume, id.Low, id.High, info.Created, info.Written, info.Changed);
            // Older file systems may only supply a 64-bit file index.
            if (!GetFileInformationByHandle(handle, out var legacy))
                throw new IOException("Windows could not identify the selected file.");
            return new(legacy.Volume, legacy.Index, 0, info.Created, info.Written, info.Changed);
        }

        [StructLayout(LayoutKind.Explicit, Size = 40)]
        private struct BasicInfo
        {
            [FieldOffset(0)] internal long Created;
            [FieldOffset(16)] internal long Written;
            [FieldOffset(24)] internal long Changed;
            [FieldOffset(32)] internal FileAttributes Attributes;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct IdInfo { internal ulong Volume, Low, High; }
        [StructLayout(LayoutKind.Explicit, Size = 52)]
        private struct LegacyInfo
        {
            [FieldOffset(28)] internal uint Volume;
            [FieldOffset(44)] internal ulong Index;
        }

        [DllImport("kernel32.dll")] private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out BasicInfo result, int size);
        [DllImport("kernel32.dll")] private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out IdInfo result, int size);
        [DllImport("kernel32.dll")] private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out LegacyInfo result);
    }
    private sealed record PendingTransfer(uint Id, CancellationTokenSource Cancellation)
    {
        internal Channel<FileTransferControl> Inbox { get; } = Channel.CreateBounded<FileTransferControl>(
            new BoundedChannelOptions(32) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
    }
}
