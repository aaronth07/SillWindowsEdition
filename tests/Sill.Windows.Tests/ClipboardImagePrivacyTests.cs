using System.Net;
using System.Net.Sockets;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Sill.Windows.Desktop;
using Sill.Windows.Host;
using Sill.Windows.Protocol;
using Sill.Windows.Viewer;

namespace Sill.Windows.Tests;

internal static class ClipboardImagePrivacyTests
{
    internal static async Task RunAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var board = new BlockingClipboard();
        await using var host = StreamHost.CreateClipboardFixture("Clipboard fixture", "missing-encoder", () => [], board);
        host.SetClipboard(true, 0);
        host.SetClipboardImages(true);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, timeout.Token);
        using var server = await listener.AcceptTcpClientAsync(timeout.Token);
        var session = host.RunSessionAsync(server.GetStream(), timeout.Token);
        host.Start();
        var stream = client.GetStream();
        try
        {
            await Wire.WriteAsync(stream, MessageKind.Hello, ViewerClient.EncodeHello(false), timeout.Token);
            await Wire.WriteAsync(stream, MessageKind.Clipboard, ViewerCommands.Clipboard(accepts: 2).Payload, timeout.Token);
            await PingAsync(stream, timeout.Token);
            board.Copy();
            await board.Started.Task.WaitAsync(TimeSpan.FromSeconds(4), timeout.Token);
            await Task.Run(() => host.SetSharingPaused(true)).WaitAsync(TimeSpan.FromSeconds(2), timeout.Token);
            await Task.Run(() => host.SetSharingPaused(false)).WaitAsync(TimeSpan.FromSeconds(2), timeout.Token);
            await Wire.WriteAsync(stream, MessageKind.Clipboard, ViewerCommands.Clipboard(accepts: 2).Payload, timeout.Token);
            await PingAsync(stream, timeout.Token);
            board.Release.Set();
            await board.Returned.Task.WaitAsync(TimeSpan.FromSeconds(2), timeout.Token);
            await Task.Delay(750, timeout.Token);
            await PingAsync(stream, timeout.Token, rejectClipboard: true);
            board.BlockNext();
            board.Copy();
            await board.Started.Task.WaitAsync(TimeSpan.FromSeconds(4), timeout.Token);
            await Task.Run(() => client.Dispose()).WaitAsync(TimeSpan.FromSeconds(2), timeout.Token);
            await session.WaitAsync(TimeSpan.FromSeconds(2), timeout.Token);
            board.Release.Set();
        }
        finally
        {
            board.Release.Set();
            client.Dispose();
        }
    }

    private static async Task PingAsync(Stream stream, CancellationToken token, bool rejectClipboard = false)
    {
        await Wire.WriteAsync(stream, MessageKind.Ping, new byte[8], token);
        while (true)
        {
            var message = await Wire.ReadAsync(stream, Wire.MaxFramePayload, token);
            if (message is null) throw new InvalidOperationException("Clipboard fixture session ended early.");
            if (rejectClipboard && message.Kind == MessageKind.Clipboard)
                throw new InvalidOperationException("An image copied before a privacy change was sent after sharing resumed.");
            if (message.Kind == MessageKind.Pong) return;
        }
    }

    private sealed class BlockingClipboard : IClipboardAccess
    {
        private int sequence;
        internal TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Returned = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ManualResetEventSlim Release = new(false);
        public uint SequenceNumber => (uint)Volatile.Read(ref sequence);
        internal void Copy() => Interlocked.Increment(ref sequence);
        internal void BlockNext()
        {
            Release.Reset();
            Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Returned = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        public bool TryRead(out string? text) { text = null; return false; }
        public bool TryWrite(string text) => false;
        public bool TryReadImage(out byte[]? image)
        {
            Started.TrySetResult();
            Release.Wait();
            image = ClipboardImage.Encode(BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 0, 0, 0, 255 }, 4));
            Returned.TrySetResult();
            return true;
        }
    }
}
