using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Sill.Windows.Audio;
using Sill.Windows.Host;
using Sill.Windows.Protocol;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class HostAudioTests
{
    internal static async Task RunAsync(bool native = false)
    {
        Protocol();
        await QueueAsync();
        Check(FdkAacEncoder.Available, "packaged AAC encoder is available to the test application");
        using (var encoder = new FdkAacEncoder())
        {
            Check(encoder.Cookie.Length > 0 && encoder.FramesPerPacket == 512 && encoder.PrimingFrames > 0,
                "ELD encoder exposes ASC, packet duration and priming");
            Check(encoder.Encode(new short[1024]) is { Length: > 0 }, "real native encoder produces an ELD access unit");
        }
        Segments();
        Pcm();
        if (native) await ProcessCaptureAsync();
        else Console.WriteLine("SKIP live process and endpoint audio capture. Supply --native for the process fixture; endpoint routing requires device validation.");
        await using (var unavailable = new StreamHost("Test host", "unused", true, () => [], audioCapability: false))
        {
            unavailable.ChangeSettings(new(null, null, null, null, null, true));
            Check(unavailable.State is { AudioAvailable: false, AudioError: not null, Settings.SendAudio: false },
                "missing codec keeps audio disabled with an accessible explanation");
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var host = new StreamHost("Test host", "unused", true, () => []);
        host.Start();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var supported = await Client.ConnectAsync(host, listener, [AudioCodec.AacEld], timeout.Token);
        await using var legacy = await Client.ConnectAsync(host, listener, null, timeout.Token);
        await using var unknown = await Client.ConnectAsync(host, listener, ["future-codec"], timeout.Token);
        await using var pcm = await Client.ConnectAsync(host, listener, [AudioCodec.Pcm16, AudioCodec.AacEld], timeout.Token, 1);
        host.ChangeSettings(new(null, null, null, null, null, true));
        await supported.SendAsync(MessageKind.SelectSource, new SourceChoice(SourceKind.Desktop).ToWire());
        await WaitAsync(() => supported.Packets.Count >= 3, timeout.Token);
        await unknown.BarrierAsync(timeout.Token);
        Check(!unknown.AnyAudio, "an unsupported peer receives no audio while other peers are streaming");
        await unknown.DisposeAsync();
        await using var pcmStereo = await Client.ConnectAsync(host, listener, [AudioCodec.Pcm16], timeout.Token);
        host.ChangeSettings(new(null, null, null, null, null, true));
        await supported.SendAsync(MessageKind.SelectSource, new SourceChoice(SourceKind.Desktop).ToWire());
        await WaitAsync(() => supported.Packets.Count >= 3, timeout.Token);
        var first = supported.Formats.Last();
        await WaitAsync(() => pcm.Packets.Count >= 3, timeout.Token);
        Check(pcm.Formats.Last() is { Codec: AudioCodec.Pcm16, Channels: 1, SampleRate: 48000, FramesPerPacket: 480 },
            "Windows peers negotiate native PCM mono alongside upstream AAC-ELD stereo");
        await WaitAsync(() => pcmStereo.Packets.Count >= 3, timeout.Token);
        Check(pcmStereo.Formats.Last() is { Codec: AudioCodec.Pcm16, Channels: 2 }, "a stereo PCM peer retains its channel preference");
        int? stereoEpoch = pcmStereo.Formats.Last().Epoch;
        host.ChangeSettings(new(null, null, null, null, null, AudioChannels: 1));
        await WaitAsync(() => pcmStereo.Formats.Last() is { Channels: 1 } format && format.Epoch != stereoEpoch, timeout.Token);
        host.ChangeSettings(new(null, null, null, null, null, AudioCodec: AudioCodec.AacEld));
        await WaitAsync(() => pcm.Formats.Last() is { Codec: AudioCodec.AacEld, Channels: 2 }, timeout.Token);
        Check(pcmStereo.Formats.Last() is { Codec: AudioCodec.Pcm16, Channels: 1 }, "a PCM-only peer keeps its compatible codec when AAC-ELD is preferred");
        host.ChangeSettings(new(null, null, null, null, null, AudioCodec: AudioCodec.Pcm16, AudioChannels: 2));
        await WaitAsync(() => pcm.Formats.Last() is { Codec: AudioCodec.Pcm16, Channels: 1 }, timeout.Token);
        Check(supported.Formats.Last() is { Codec: AudioCodec.AacEld, Channels: 2 }, "upstream-only peers retain AAC-ELD stereo when PCM is preferred");
        Check(first is { Codec: AudioCodec.AacEld, Source: "test", SampleRate: 48000, Channels: 2 },
            "synthetic host emits negotiated ELD test audio");
        Check(supported.Packets.First().SegmentStart && supported.Packets.First().Sequence == 0,
            "new epoch starts with decoder reset and sequence zero");
        Check(legacy.Packets.IsEmpty && legacy.Formats.IsEmpty && unknown.Packets.IsEmpty,
            "legacy and unsupported clients receive no audio");

        first = supported.Formats.Last();
        host.SetPairingVisible(true);
        await AssertSilentAsync(supported, timeout.Token);
        await AssertSilentAsync(pcm, timeout.Token);
        host.SetPairingVisible(false);
        await WaitAsync(() => supported.Formats.Last().Epoch != first.Epoch, timeout.Token);
        int? resumed = supported.Formats.Last().Epoch;
        host.SetSharingPaused(true);
        await AssertSilentAsync(supported, timeout.Token);
        host.SetSharingPaused(false);
        await WaitAsync(() => supported.Formats.Last().Epoch != resumed, timeout.Token);
        resumed = supported.Formats.Last().Epoch;
        host.ChangeSettings(new(null, null, null, null, null, false));
        await AssertSilentAsync(supported, timeout.Token);
        host.ChangeSettings(new(null, null, null, null, null, true));
        await WaitAsync(() => supported.Formats.Last().Epoch != resumed, timeout.Token);
        await supported.SendAsync(MessageKind.SelectSource, new SourceChoice(SourceKind.Window, 1).ToWire());
        await AssertSilentAsync(supported, timeout.Token);
        await AssertSilentAsync(pcm, timeout.Token);
        await supported.SendAsync(MessageKind.SelectSource, new SourceChoice(SourceKind.None).ToWire());
        await AssertSilentAsync(supported, timeout.Token);
        int formats = supported.Formats.Count;
        await supported.SendAsync(MessageKind.SelectSource, new SourceChoice(SourceKind.Desktop).ToWire());
        await WaitAsync(() => supported.Formats.Count > formats, timeout.Token);
        Check(!legacy.AnyAudio && !unknown.AnyAudio, "negotiation remains enforced across restarts");
    }

    private static void Protocol()
    {
        Check(AudioCodec.Choose(["other", AudioCodec.AacEld], AudioCodec.AacEld) == AudioCodec.AacEld &&
            AudioCodec.Choose(null, AudioCodec.AacEld) is null, "audio codec negotiation honors supported offers");
        Check(AudioMessage.Parse([1, (byte)'{', (byte)'}'])?.Format is { Codec: null }, "optional format fields accept older hosts");
        var encoded = AudioMessage.SerializePackets(new(65535, uint.MaxValue, true, [[0x12, 0x34], []]));
        Check(Convert.ToHexString(encoded) == "02FFFFFFFFFFFF0102000212340000", "Swift binary audio packet layout");
        var parsed = AudioMessage.Parse(encoded)?.Packets;
        Check(parsed is { Epoch: 65535, Sequence: uint.MaxValue, SegmentStart: true } && parsed.Packets.Length == 2,
            "audio packet parser preserves epoch and sequence wrap boundaries");
        for (int size = 0; size < encoded.Length; size++)
            Check(AudioMessage.Parse(encoded.AsSpan(0, size)) is null, "truncated audio packets are rejected");
        Check(AudioMessage.Parse(encoded.Concat(new byte[] { 0 }).ToArray()) is null &&
            AudioMessage.Parse(new byte[AudioMessage.MaxPacketsPayload + 1]) is null &&
            AudioMessage.Parse([255]) is null, "audio packet extensions and oversized payloads are skipped");
    }

    private static void Pcm()
    {
        Check(AudioCodec.Negotiate([AudioCodec.AacEld], AudioCodec.Pcm16, true) == AudioCodec.AacEld &&
            AudioCodec.Negotiate([AudioCodec.Pcm16, AudioCodec.AacEld], AudioCodec.AacEld, true) == AudioCodec.AacEld &&
            AudioCodec.Negotiate([AudioCodec.AacEld], "auto", false) is null &&
            AudioCodec.Negotiate([AudioCodec.Pcm16], "auto", false) == AudioCodec.Pcm16,
            "codec preferences preserve upstream fallback and native PCM without an AAC library");
        short[] input = new short[960];
        for (int i = 0; i < 480; i++) { input[i * 2] = (short)(i - 240); input[i * 2 + 1] = (short)(240 - i); }
        foreach (int channels in new[] { 1, 2 })
        {
            var result = new List<(AudioFormat Format, AudioPackets Packets, double Time)>();
            using var encoder = new PcmAudioPacketEncoder(42, channels, "test", null,
                (format, packets, timestamp) => result.Add((format, packets, timestamp)));
            encoder.Push(input.AsSpan(0, 480), 100);
            encoder.Push(input.AsSpan(480), 100.005);
            encoder.Push(input, 100.010);
            encoder.Push(input, 101);
            Check(result.Count == 3 && result[0].Packets.SegmentStart && !result[1].Packets.SegmentStart &&
                result[2].Packets.SegmentStart && result[2].Packets.Sequence == 2 && result[2].Time == 101,
                "PCM packetization retains partial frames, sequence progression, and discontinuity boundaries");
            var first = result[0];
            Check(AudioCodec.ValidPcm(first.Format) && first.Packets.Epoch == 42 && first.Time == 100 &&
                first.Packets.Packets[0].Length == channels * 960,
                "PCM declares bounded 48 kHz 16-bit packets with no codec priming");
            var decoded = new short[960];
            Check(ViewerAudioPlayback.DecodePcm(first.Format, first.Packets.Packets[0], decoded) &&
                (channels == 2 ? decoded.SequenceEqual(input) : decoded.All(sample => sample == 0)),
                "PCM stereo round trips exactly and mono downmixes without integer overflow");
            Check(!ViewerAudioPlayback.DecodePcm(first.Format, first.Packets.Packets[0].AsSpan(1), decoded) &&
                !ViewerAudioPlayback.DecodePcm(first.Format with { Channels = 8 }, first.Packets.Packets[0], decoded) &&
                !AudioCodec.ValidPcm(first.Format with { SampleRate = 96000 }) &&
                !AudioCodec.ValidPcm(first.Format with { PrimingFrames = 1 }),
                "PCM rejects incomplete frames, unsupported channel layouts, rates, and codec priming");
        }
        Check(!AudioEndpoints.ValidId("") && !AudioEndpoints.ValidId("bad\0device") && !AudioEndpoints.ValidId(new string('x', 1025)),
            "invalid endpoint identifiers are rejected before device access");
        Check(EndpointAudioCapture.TryOpen("missing.test.output") is null &&
            AudioEndpoints.Playback("missing.test.output", capture: true).Last().Name == "Unavailable device (audio paused)",
            "absent capture outputs remain visible and cannot silently broaden capture");
        using (AudioCaptureGuard.Acquire("test.output"))
        {
            using (AudioCaptureGuard.Acquire("test.output"))
                Check(AudioCaptureGuard.IsCaptured("test.output") && !AudioCaptureGuard.IsCaptured("another.output"),
                    "endpoint capture silences only playback on its own output");
            Check(AudioCaptureGuard.IsCaptured("test.output"), "overlapping captures retain playback suppression until the final owner leaves");
        }
        Check(!AudioCaptureGuard.IsCaptured("test.output"), "stopping endpoint capture releases its playback suppression");
    }

    private static async Task ProcessCaptureAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var capture = Task.Run(() => ProcessAudioCapture.RunAsync(Environment.ProcessId, (samples, _) =>
            Check(samples.Length % 2 == 0, "process loopback delivers complete stereo frames"), stop.Token,
            () => started.TrySetResult()));
        if (await Task.WhenAny(started.Task, capture).WaitAsync(timeout.Token) == capture) await capture;
        await started.Task.WaitAsync(timeout.Token);
        await Task.Delay(120, timeout.Token);
        await stop.CancelAsync();
        await Throws<OperationCanceledException>(() => capture);
    }

    private static void Segments()
    {
        var packets = new List<(AudioPackets Packets, double Time)>();
        using var encoder = new AudioPacketEncoder(7, "test", null, (_, packet, timestamp) => packets.Add((packet, timestamp)));
        encoder.Push(new short[512], 100);
        encoder.Push(new short[512], 100 + 256 / 48000d);
        encoder.Push(new short[1024], 100 + 512 / 48000d);
        encoder.Push(new short[512], 101);
        encoder.Push(new short[1024], 102);
        Check(packets.Count == 3 && packets[0].Packets.SegmentStart && !packets[1].Packets.SegmentStart &&
            packets[2].Packets is { SegmentStart: true, Sequence: 2, Epoch: 7 },
            "capture gaps discard partial PCM and reset the codec while preserving epoch sequence");
        Check(Math.Abs(packets[2].Time - packets[0].Time - 2) < 0.0001,
            "capture resumes at its actual wall-clock timestamp after silence");
    }

    private static async Task QueueAsync()
    {
        using var outbox = new SessionOutbox();
        using var stream = new MemoryStream();
        using var stop = new CancellationTokenSource();
        var format = new AudioFormat(AudioCodec.AacEld, Epoch: 1);
        Check(!outbox.AddAudio(format, new(2, 0, true, [[1]]), 0), "mismatched format and packet epochs are refused");
        for (uint i = 0; i < 99; i++)
            Check(outbox.AddAudio(format, new(1, i, i == 0, [[1]]), i), "audio queue accepts bounded packets");
        Check(!outbox.AddAudio(format, new(1, 99, false, [[1]]), 99), "audio queue drops excess packets independently of controls");
        Check(outbox.Add(MessageKind.Tick, []), "audio cannot fill the control queue");
        outbox.ClearAudio();
        outbox.AddAudio(format with { Epoch = 2 }, new(2, 0, true, [[2]]), 2.5);
        var writing = outbox.WriteAsync(stream, () => true, () => true, stop.Token);
        await stop.CancelAsync();
        await Throws<OperationCanceledException>(() => writing);
        stream.Position = 0;
        Check((await Wire.ReadAsync(stream, 4096, default))?.Kind == MessageKind.Tick, "control remains ahead of audio");
        var config = await Wire.ReadAsync(stream, 4096, default);
        var sound = await Wire.ReadAsync(stream, 4096, default);
        Check(AudioMessage.Parse(config!.Payload)?.Format?.Epoch == 2 &&
            AudioMessage.Parse(sound!.Payload)?.Packets?.Epoch == 2 && sound.Timestamp == 2.5,
            "clearing audio removes stale epochs and format precedes the next timestamped packets");
    }

    private static async Task AssertSilentAsync(Client client, CancellationToken ct)
    {
        // The ordered ping barrier drains any bytes already written before the change.
        await client.BarrierAsync(ct);
        int count = client.Packets.Count;
        await Task.Delay(180, ct);
        Check(client.Packets.Count == count, "audio is silent while sharing is disabled or private");
    }

    private static async Task WaitAsync(Func<bool> condition, CancellationToken ct)
    {
        while (!condition()) await Task.Delay(20, ct);
    }

    private sealed class Client : IAsyncDisposable
    {
        private readonly TcpClient socket, server;
        private readonly CancellationTokenSource lifetime;
        private readonly Task session, reading;
        internal ConcurrentQueue<AudioFormat> Formats { get; } = new();
        internal ConcurrentQueue<AudioPackets> Packets { get; } = new();
        internal bool AnyAudio;
        private TaskCompletionSource? barrier;
        private bool disposed;

        private Client(TcpClient socket, TcpClient server, StreamHost host, CancellationToken ct)
        {
            this.socket = socket;
            this.server = server;
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            session = host.RunSessionAsync(server.GetStream(), lifetime.Token);
            reading = ReadAsync();
        }

        internal static async Task<Client> ConnectAsync(StreamHost host, TcpListener listener, string[]? codecs, CancellationToken ct, int channels = 2)
        {
            var socket = new TcpClient();
            await socket.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, ct);
            var server = await listener.AcceptTcpClientAsync(ct);
            var client = new Client(socket, server, host, ct);
            await client.SendAsync(MessageKind.Hello, new { protocol = 1, audio = codecs, audioChannels = channels });
            await client.BarrierAsync(ct);
            return client;
        }

        internal ValueTask SendAsync(MessageKind kind, object payload) =>
            Wire.WriteAsync(socket.GetStream(), kind, Wire.Encode(payload), lifetime.Token);

        internal async Task BarrierAsync(CancellationToken ct)
        {
            barrier = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await Wire.WriteAsync(socket.GetStream(), MessageKind.Ping, new byte[8], ct);
            await barrier.Task.WaitAsync(ct);
        }

        private async Task ReadAsync()
        {
            while (await Wire.ReadAsync(socket.GetStream(), Wire.MaxClientPayload, lifetime.Token) is { } message)
            {
                if (message.Kind == MessageKind.Pong) barrier?.TrySetResult();
                if (message.Kind != MessageKind.Audio) continue;
                AnyAudio = true;
                var audio = AudioMessage.Parse(message.Payload);
                Check(audio is not null, "host audio packet parses");
                if (audio!.Format is { } format) Formats.Enqueue(format);
                if (audio.Packets is { } packets) Packets.Enqueue(packets);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (disposed) return;
            disposed = true;
            await lifetime.CancelAsync();
            try { await Task.WhenAll(session, reading); }
            catch (Exception error) when (error is OperationCanceledException or IOException) { }
            socket.Dispose(); server.Dispose(); lifetime.Dispose();
        }
    }
}
