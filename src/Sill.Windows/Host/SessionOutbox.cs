using Sill.Windows.Protocol;
using Sill.Windows.Video;

namespace Sill.Windows.Host;

internal sealed class SessionOutbox : IDisposable
{
    private const int ControlLimit = 32;
    private readonly object gate = new();
    private readonly Queue<(WireMessage Message, long? DesktopVersion)> control = new();
    private long desktopVersion;
    private long clipboardVersion;
    private readonly Queue<(WireMessage Message, bool? StandardCursor)> assets = new();
    private long assetVersion;
    private readonly Queue<WireMessage> audio = new();
    private readonly SemaphoreSlim ready = new(0, 1);
    // Capture can deliver several complete access units in a single pipe read.
    // Keep a short decodable burst while the network writer is busy.
    private readonly Queue<EncodedVideoFrame> frames = new(4);
    private int frameBytes;
    private byte[]? pointer;
    private bool needsKeyframe = true;
    private long frameVersion;
    private long audioVersion;
    private ushort? audioEpoch;

    internal bool AddAudio(AudioFormat format, AudioPackets packets, double timestamp)
    {
        if (format.Epoch != packets.Epoch || !double.IsFinite(timestamp)) return false;
        byte[] packetPayload = AudioMessage.SerializePackets(packets);
        lock (gate)
        {
            if (audioEpoch != packets.Epoch)
            {
                byte[] formatPayload = AudioMessage.SerializeFormat(format);
                audio.Clear();
                audio.Enqueue(new(MessageKind.Audio, timestamp, false, formatPayload));
                audioEpoch = packets.Epoch;
                Interlocked.Increment(ref audioVersion);
            }
            if (audio.Count >= 100) return false;
            audio.Enqueue(new(MessageKind.Audio, timestamp, false, packetPayload));
            Signal();
            return true;
        }
    }

    internal void ClearAudio()
    {
        lock (gate)
        {
            audio.Clear();
            audioEpoch = null;
            Interlocked.Increment(ref audioVersion);
        }
    }

    internal bool Add(MessageKind kind, byte[] payload, bool containsDesktopData = false, Func<bool>? canSend = null)
    {
        lock (gate)
        {
            if (kind == MessageKind.Clipboard) ClearClipboard();
            if (control.Count >= ControlLimit)
                return false;
            control.Enqueue((new WireMessage(kind, 0, false, payload) { CanSend = canSend }, containsDesktopData || kind == MessageKind.MacMenu ? desktopVersion : null));
            Signal();
            return true;
        }
    }

    internal void AddAsset(MessageKind kind, byte[] payload)
    {
        if (kind is not (MessageKind.Thumbnail or MessageKind.AppIcon or MessageKind.CursorShape))
            throw new ArgumentOutOfRangeException(nameof(kind));
        lock (gate)
        {
            if (assets.Count == 32) assets.Dequeue();
            assets.Enqueue((new(kind, 0, false, payload), null));
            Signal();
        }
    }

    internal void AddCursorShape(byte[] payload, bool standard, Func<bool>? canSend = null)
    {
        lock (gate)
        {
            if (assets.Count == 32) assets.Dequeue();
            assets.Enqueue((new WireMessage(MessageKind.CursorShape, 0, false, payload) { CanSend = canSend }, standard));
            Signal();
        }
    }

    internal void ClearAssets()
    {
        lock (gate)
        {
            assets.Clear();
            Interlocked.Increment(ref assetVersion);
        }
    }

    internal void AddFrame(EncodedVideoFrame next)
    {
        lock (gate)
        {
            bool independent = next.IsKeyframe && next.ParameterSets is not null;
            if (independent)
            {
                frames.Clear();
                frameBytes = 0;
                needsKeyframe = false;
            }
            if (needsKeyframe) return;
            int size = next.Payload.Length + (next.ParameterSets?.Length ?? 0);
            if (frames.Count >= 4 || (frames.Count > 0 && size > (16 << 20) - frameBytes))
            {
                needsKeyframe = true;
                return;
            }
            frames.Enqueue(next);
            frameBytes += size;
            Signal();
        }
    }

    internal void ClearFrame()
    {
        lock (gate)
        {
            frames.Clear();
            frameBytes = 0;
            pointer = null;
            needsKeyframe = true;
            Interlocked.Increment(ref frameVersion);
        }
    }

    internal void SetPointer(byte[] payload)
    {
        lock (gate)
        {
            pointer = payload;
            Signal();
        }
    }

    internal void ClearClipboard()
    {
        lock (gate)
        {
            Interlocked.Increment(ref clipboardVersion);
            int count = control.Count;
            for (int i = 0; i < count; i++)
            {
                var item = control.Dequeue();
                if (item.Message.Kind != MessageKind.Clipboard)
                    control.Enqueue(item);
            }
        }
    }

    internal void ClearDesktopData()
    {
        lock (gate)
        {
            Interlocked.Increment(ref desktopVersion);
            int count = control.Count;
            for (int i = 0; i < count; i++)
            {
                var pending = control.Dequeue();
                if (pending.DesktopVersion is null) control.Enqueue(pending);
            }
        }
    }

    internal async Task WriteAsync(Stream stream, Func<bool> allowVideo, Func<bool> allowClipboard, CancellationToken ct,
        Func<WireMessage, bool>? allowAsset = null)
    {
        bool videoDue = false;
        while (true)
        {
            await ready.WaitAsync(ct).ConfigureAwait(false);
            WireMessage? message;
            bool? standardCursor = null;
            EncodedVideoFrame? video = null;
            byte[]? pointerReport = null;
            long version, soundVersion, imagesVersion, clipVersion;
            long? metadataVersion;
            lock (gate)
            {
                version = frameVersion;
                soundVersion = audioVersion;
                imagesVersion = assetVersion;
                clipVersion = clipboardVersion;
                bool hasControl = control.TryDequeue(out var queued);
                message = queued.Message;
                metadataVersion = queued.DesktopVersion;
                if (!hasControl)
                {
                    if (frames.Count > 0 && (videoDue || (audio.Count == 0 && assets.Count == 0 && pointer is null)))
                    {
                        video = frames.Dequeue();
                        frameBytes -= video.Payload.Length + (video.ParameterSets?.Length ?? 0);
                    }
                    else if (audio.TryDequeue(out var sound))
                        message = sound;
                    else if (assets.TryDequeue(out var asset))
                    {
                        message = asset.Message;
                        standardCursor = asset.StandardCursor;
                    }
                    else if (pointer is not null)
                    {
                        pointerReport = pointer;
                        pointer = null;
                    }
                    // Alternate picture and auxiliary traffic when both are queued.
                    // A full thumbnail strip must not delay video until every PNG is sent.
                    videoDue = video is null;
                }
                if (control.Count > 0 || audio.Count > 0 || assets.Count > 0 || frames.Count > 0 || pointer is not null)
                    Signal();
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(3 + (message?.Kind == MessageKind.Clipboard ? message.Payload.Length / 250000d : 0)));
            if (message is not null && (message.CanSend?.Invoke() ?? true) && (metadataVersion is null || (metadataVersion == Interlocked.Read(ref desktopVersion) && allowVideo())) &&
                (message.Kind != MessageKind.Clipboard || (clipVersion == Interlocked.Read(ref clipboardVersion) && allowClipboard())) &&
                (message.Kind != MessageKind.Audio || (soundVersion == Interlocked.Read(ref audioVersion) && allowVideo())) &&
                (message.Kind is not (MessageKind.Thumbnail or MessageKind.AppIcon or MessageKind.CursorShape) ||
                    (imagesVersion == Interlocked.Read(ref assetVersion) && allowVideo() && (allowAsset?.Invoke(message) ?? true))))
            {
                if (standardCursor is { } standard)
                    await Wire.WriteCursorAsync(stream, message.Payload, standard, deadline.Token, message.Timestamp).ConfigureAwait(false);
                else
                    await Wire.WriteAsync(stream, message.Kind, message.Payload, deadline.Token, message.Timestamp).ConfigureAwait(false);
            }
            if (pointerReport is not null && version == Interlocked.Read(ref frameVersion) && allowVideo())
                await Wire.WriteAsync(stream, MessageKind.MacPointer, pointerReport, deadline.Token).ConfigureAwait(false);
            if (video is null || version != Interlocked.Read(ref frameVersion) || !allowVideo())
                continue;
            if (video.ParameterSets is not null)
                await Wire.WriteAsync(stream, MessageKind.ParameterSets, video.ParameterSets, deadline.Token,
                    video.Timestamp).ConfigureAwait(false);
            if (version == Interlocked.Read(ref frameVersion) && allowVideo())
                await Wire.WriteAsync(stream, MessageKind.Frame, video.Payload, deadline.Token,
                    video.Timestamp, video.IsKeyframe).ConfigureAwait(false);
        }
    }

    private void Signal()
    {
        if (ready.CurrentCount == 0)
            ready.Release();
    }

    public void Dispose() => ready.Dispose();
}
