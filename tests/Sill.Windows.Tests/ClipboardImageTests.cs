using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Threading.Channels;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Sill.Windows.Desktop;
using Sill.Windows.Host;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Viewer;

namespace Sill.Windows.Tests;

internal static class ClipboardImageTests
{
    internal static async Task RunAsync()
    {
        byte[] first = Image(2, 2, 19), second = Image(3, 2, 71);
        Codec(first);
        await FramingAsync();
        await SynchronizationAsync(first, second);
        await PairedTlsAsync(first, second, remote: false);
        await PairedTlsAsync(first, second, remote: true);
        Console.WriteLine("PASS image clipboard conversion, bounded framing, opt-in, ordered paste, and paired synthetic TLS");
    }

    private static void Codec(byte[] image)
    {
        Check(ClipboardImage.TryToDib(image, out var dib) && dib is not null, "PNG decodes to DIBV5");
        Check(ClipboardImage.TryFromDib(dib!, out var roundTrip) && SamePixels(image, roundTrip!), "DIBV5 preserves pixels and alpha");
        Check(!ClipboardImage.TryFromDib(dib![..^1], out _), "truncated DIB rejected");
        var huge = dib.ToArray(); BinaryPrimitives.WriteInt32LittleEndian(huge.AsSpan(4), int.MaxValue);
        Check(!ClipboardImage.TryFromDib(huge, out _), "oversized DIB rejected before allocation");
        var invalidMasks = dib.ToArray(); BinaryPrimitives.WriteUInt32LittleEndian(invalidMasks.AsSpan(40), 7);
        Check(!ClipboardImage.TryFromDib(invalidMasks, out _), "unsupported masks rejected");
        var plain = new byte[40 + 8 * 2];
        BinaryPrimitives.WriteUInt32LittleEndian(plain, 40);
        BinaryPrimitives.WriteInt32LittleEndian(plain.AsSpan(4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(plain.AsSpan(8), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(plain.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(plain.AsSpan(14), 24);
        plain[42] = 255; plain[48] = 255;
        Check(ClipboardImage.TryFromDib(plain, out var bottomUp) && ClipboardImage.TryDecode(bottomUp!, out var bitmap), "24-bit bottom-up DIB supported");
        Check(!ClipboardImage.TryDecode(image[..12], out _) && !ClipboardImage.IsImage(new byte[ClipboardImage.MaxBytes + 1]), "damaged and oversized images rejected");
        using var tooWideStream = new MemoryStream();
        var tooWideEncoder = new PngBitmapEncoder();
        tooWideEncoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(8193, 1, 96, 96, PixelFormats.Bgra32, null, new byte[8193 * 4], 8193 * 4)));
        tooWideEncoder.Save(tooWideStream);
        Check(!ClipboardImage.TryDecode(tooWideStream.ToArray(), out _), "encoded dimension limit checked");
        var photo = Image(1024, 1024, 37);
        Check(photo.Length > ClipboardImage.AwayBytes && photo.Length < ClipboardImage.MaxBytes, "large synthetic image exercises route fitting");
        var fitted = ClipboardImage.Fit(photo, ClipboardImage.AwayBytes);
        Check(fitted is { Length: <= ClipboardImage.AwayBytes } && ClipboardImage.TryDecode(fitted, out var smaller) && smaller!.PixelWidth < 1024,
            "away image fits 2 MiB through bounded scaling");
        Check(ClipboardImage.Fit(photo)!.SequenceEqual(photo), "LAN image retains original pixels up to 8 MiB");
        using var jpegBytes = new MemoryStream();
        var jpeg = new JpegBitmapEncoder();
        ClipboardImage.TryDecode(image, out var source); jpeg.Frames.Add(BitmapFrame.Create(source!)); jpeg.Save(jpegBytes);
        Check(ClipboardImage.TryToDib(jpegBytes.ToArray(), out _), "JPEG converts to Windows bitmap");
        ClipboardImage.TryDecode(Image(3, 2, 73), out var landscape);
        using var portraitBytes = new MemoryStream();
        var portrait = new JpegBitmapEncoder();
        var metadata = new BitmapMetadata("jpg"); metadata.SetQuery("/app1/ifd/{ushort=274}", (ushort)6);
        portrait.Frames.Add(BitmapFrame.Create(landscape!, null, metadata, null)); portrait.Save(portraitBytes);
        Check(ClipboardImage.TryDecode(portraitBytes.ToArray(), out var upright) && upright!.PixelWidth == 2 && upright.PixelHeight == 3,
            "JPEG camera orientation applies to Windows bitmap pixels");
    }

    private static async Task FramingAsync()
    {
        // A payload above the general client limit is allocated only after explicit image negotiation.
        var payload = new byte[Wire.MaxClientPayload + 1];
        using var stream = new MemoryStream();
        await Wire.WriteAsync(stream, MessageKind.Clipboard, payload, default);
        stream.Position = 0;
        await RejectAsync(() => Wire.ReadAsync(stream, Wire.MaxClientPayload, default), "unnegotiated large clipboard rejected");
        stream.Position = 0;
        Check((await Wire.ReadAsync(stream, Wire.MaxClientPayload, default, Wire.MaxClipboardPayload))?.Payload.Length == payload.Length,
            "negotiated clipboard gets independent cap");
        stream.Position = 0; stream.WriteByte((byte)MessageKind.Input); stream.Position = 0;
        await RejectAsync(() => Wire.ReadAsync(stream, Wire.MaxClientPayload, default, Wire.MaxClipboardPayload), "image cap never increases input cap");
    }

    private static async Task SynchronizationAsync(byte[] first, byte[] second)
    {
        var board = new MemoryClipboard(); board.CopyImage(first);
        var messages = new ConcurrentQueue<WireMessage>();
        ViewerClipboardSync? service = null;
        service = new(board, message =>
        {
            messages.Enqueue(message);
            if (message.Kind == MessageKind.Ping) service!.ReceivePong(message.Payload);
            return true;
        }, _ => { }, TimeSpan.FromMilliseconds(150), TimeSpan.Zero);
        await using (service)
        {
            service.Configure(true, true, true);
            await service.FlushAsync();
            Check(board.ImageReads == 0 && Images() == 0, "text consent never reads images");
            service.SetHostAvailable(true, images: true);
            board.CopyImage(second);
            await service.FlushAsync();
            Check(board.ImageReads == 0 && Images() == 0, "host capability cannot enable a text-only user's images");
            service.Configure(true, true, true, images: true);
            await service.FlushAsync();
            Check(Images() == 0 && messages.Any(message => Wire.Decode<RemoteClipboard>(message.Payload)?.Accepts == 2), "image opt-in advertises without sending earlier copies");
            board.CopyImage(second);
            await service.FlushAsync();
            Check(Images() == 1, "new image goes over shared ordered flow");
            service.Receive(first);
            await service.FlushAsync();
            Check(board.Image?.SequenceEqual(first) == true && Images() == 1, "remote image writes without echo");
            board.CopyImage(second);
            service.TryQueue(ViewerCommands.Key(25, true, 0x100000));
            service.TryQueue(ViewerCommands.Key(25, false));
            await service.FlushAsync();
            var ordered = messages.ToArray(); int paste = Array.FindLastIndex(ordered, item => item.Kind == MessageKind.Input && Wire.Decode<System.Text.Json.JsonElement>(item.Payload).GetProperty("key").GetProperty("down").GetBoolean());
            Check(paste > 1 && ordered[paste - 1].Kind == MessageKind.Ping && Wire.Decode<RemoteClipboard>(ordered[paste - 2].Payload)?.Image is not null,
                "image receipt precedes paste key");
            service.Configure(true, true, true, images: false);
            await service.FlushAsync(); int reads = board.ImageReads, writes = board.ImageWrites;
            service.Receive(first); board.CopyImage(first);
            await service.FlushAsync();
            Check(board.ImageReads == reads && board.ImageWrites == writes, "image opt-out gates native image reads and writes");
            Check(messages.Where(item => item.Kind == MessageKind.Clipboard && Wire.Decode<RemoteClipboard>(item.Payload)?.Image is not null)
                .All(item => item.CanSend?.Invoke() == false), "queued image transmissions are revoked before framing");
            service.Configure(true, false, true, images: true);
            await service.FlushAsync(); service.Receive(second);
            await service.FlushAsync();
            Check(board.ImageReads == reads && board.ImageWrites == writes, "host lock gates all image access");
        }
        int Images() => messages.Count(item => item.Kind == MessageKind.Clipboard && Wire.Decode<RemoteClipboard>(item.Payload)?.Image is not null);
    }

    private static async Task PairedTlsAsync(byte[] first, byte[] second, bool remote)
    {
        var directory = Directory.CreateTempSubdirectory("sill-image-clipboard-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var hostIdentity = HostIdentity.CreateEphemeral();
            using var viewerIdentity = HostIdentity.CreateEphemeral();
            using var pairing = new PairingManager(hostIdentity, null, "Clipboard fixture");
            var hostBoard = new MemoryClipboard(); var viewerBoard = new MemoryClipboard();
            int port = 0;
            string missingTool = Path.Combine(directory.FullName, "unused-encoder.exe");
            await using var host = StreamHost.CreateClipboardFixture("Clipboard fixture", missingTool,
                () => hostIdentity.CreateSignedHostInfo("Clipboard fixture", port), hostBoard);
            host.SetClipboard(true, 0); host.SetClipboardImages(true);
            await using var listener = new LanServer(hostIdentity, pairing, (stream, _, token) => host.RunSessionAsync(stream, token, remoteRoute: remote));
            await listener.StartAsync(0, timeout.Token, loopbackOnly: true); port = listener.Port;
            host.Start();
            var viewer = new ViewerClient(viewerIdentity, Path.Combine(directory.FullName, "hosts.dpapi"), missingTool);
            await viewer.PairAsync("127.0.0.1", port, pairing.OpenPairingWindow(port).Code, timeout.Token);
            var outbound = Channel.CreateUnbounded<WireMessage>();
            await using var sync = new ViewerClipboardSync(viewerBoard, message => outbound.Writer.TryWrite(message), _ => { });
            var catalogs = new ConcurrentQueue<RemoteCatalog>();
            using var connected = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var viewing = viewer.ViewAsync("127.0.0.1", port, outbound.Reader, catalog => catalogs.Enqueue(catalog),
                frame => frame.Dispose(), connected.Token,
                new ViewerCallbacks(Clipboard: value => { if (value.Image is { } image) sync.Receive(image); else if (value.Text is { } text) sync.Receive(text); },
                    PongPayload: sync.ReceivePong));
            try
            {
                await UntilAsync(() => catalogs.Any(value => value.Clipboard == 2), viewing, timeout.Token);
                sync.Configure(true, true, true, images: true);
                await sync.FlushAsync();
                // The subscribed viewer is known to the host after its receipt arrives.
                await Task.Delay(350, timeout.Token);
                hostBoard.CopyImage(first);
                await UntilAsync(() => viewerBoard.Image?.SequenceEqual(first) == true, viewing, timeout.Token);
                viewerBoard.CopyImage(second);
                await sync.FlushAsync();
                await UntilAsync(() => hostBoard.Image?.SequenceEqual(second) == true, viewing, timeout.Token);
                Check(hostBoard.ImageWrites == 1 && viewerBoard.ImageWrites == 1, "paired TLS synchronizes both directions without echo");
                sync.Configure(true, true, true, images: true, away: remote);
                await sync.FlushAsync();
                var large = Image(1024, 1024, 41);
                viewerBoard.CopyImage(large);
                await sync.FlushAsync();
                await UntilAsync(() => hostBoard.ImageWrites >= 2, viewing, timeout.Token);
                Check(remote ? hostBoard.Image is { Length: <= ClipboardImage.AwayBytes } : hostBoard.Image!.SequenceEqual(large),
                    "viewer preserves LAN image and fits remote image to 2 MiB");
                await Task.Delay(300, timeout.Token);
                // Receivers accept the documented 8 MiB cap even on an away route.
                int beforeLargeReceive = hostBoard.ImageWrites;
                outbound.Writer.TryWrite(ViewerCommands.Clipboard(image: large));
                await UntilAsync(() => hostBoard.ImageWrites > beforeLargeReceive, viewing, timeout.Token);
                Check(hostBoard.Image!.SequenceEqual(large), "remote receiver accepts image over 2 MiB within 8 MiB cap");
                int viewerWrites = viewerBoard.ImageWrites;
                var hostLarge = Image(1024, 1024, 42);
                hostBoard.CopyImage(hostLarge);
                await UntilAsync(() => viewerBoard.ImageWrites > viewerWrites, viewing, timeout.Token);
                Check(remote ? viewerBoard.Image is { Length: <= ClipboardImage.AwayBytes } : viewerBoard.Image!.SequenceEqual(hostLarge),
                    "host preserves LAN image and fits remote image to 2 MiB");
                await Task.Delay(300, timeout.Token);
                int hostWrites = hostBoard.ImageWrites;
                host.SetClipboardImages(false);
                await UntilAsync(() => catalogs.Any(value => value.Clipboard == 1), viewing, timeout.Token);
                outbound.Writer.TryWrite(ViewerCommands.Clipboard(image: first));
                await Task.Delay(350, timeout.Token);
                Check(hostBoard.ImageWrites == hostWrites, "host image opt-out rejects incoming image");
                host.SetClipboard(false, 0);
                int hostReads = hostBoard.ImageReads;
                hostBoard.CopyImage(first);
                await Task.Delay(350, timeout.Token);
                Check(hostBoard.ImageReads == hostReads, "host master opt-out stops clipboard polling");
            }
            finally
            {
                await connected.CancelAsync(); outbound.Writer.TryComplete();
                try { await viewing; } catch (OperationCanceledException) when (connected.IsCancellationRequested) { }
            }
        }
        finally { directory.Delete(true); }
    }

    private static async Task UntilAsync(Func<bool> condition, Task connection, CancellationToken token)
    {
        while (!condition())
        {
            if (connection.IsCompleted) { await connection; throw new InvalidOperationException("Synthetic clipboard connection ended early."); }
            await Task.Delay(25, token);
        }
    }

    private static byte[] Image(int width, int height, int seed)
    {
        var pixels = new byte[width * height * 4]; new Random(seed).NextBytes(pixels);
        return ClipboardImage.Encode(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4))!;
    }
    private static bool SamePixels(byte[] first, byte[] second)
    {
        if (!ClipboardImage.TryDecode(first, out var a) || !ClipboardImage.TryDecode(second, out var b)) return false;
        var x = new byte[a!.PixelWidth * a.PixelHeight * 4]; var y = new byte[b!.PixelWidth * b.PixelHeight * 4];
        a.CopyPixels(x, a.PixelWidth * 4, 0); b.CopyPixels(y, b.PixelWidth * 4, 0);
        return x.SequenceEqual(y);
    }
    private static async Task RejectAsync(Func<Task<WireMessage?>> action, string name)
    {
        try { await action(); } catch (InvalidDataException) { return; }
        throw new InvalidOperationException(name);
    }
    private static void Check(bool condition, string name) { if (!condition) throw new InvalidOperationException(name); }

    private sealed class MemoryClipboard : IViewerClipboard
    {
        private readonly object gate = new();
        private byte[]? image; private string? text; private uint sequence;
        internal int ImageReads, ImageWrites;
        internal byte[]? Image { get { lock (gate) return image; } }
        public uint SequenceNumber { get { lock (gate) return sequence; } }
        internal void CopyImage(byte[] value) { lock (gate) { image = value; text = null; sequence++; } }
        public bool TryRead(out string? value) { lock (gate) { value = text; return text is not null; } }
        public bool TryWrite(string value) { lock (gate) { text = value; image = null; sequence++; return true; } }
        public bool TryReadImage(out byte[]? value) { lock (gate) { ImageReads++; value = image; return image is not null; } }
        public bool TryWriteImage(byte[] value) { lock (gate) { ImageWrites++; image = value; text = null; sequence++; return true; } }
    }
}
