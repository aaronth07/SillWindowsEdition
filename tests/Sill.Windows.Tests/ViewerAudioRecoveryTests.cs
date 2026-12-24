using System.Runtime.InteropServices;
using NAudio.Wave;
using Sill.Windows.Audio;
using Sill.Windows.Protocol;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class ViewerAudioRecoveryTests
{
    internal static void Run()
    {
        StartupUnavailable();
        DefaultChangesAndMute();
        ExplicitSelection();
        OutputFailure();
        ChannelLayouts();
        MonoRecovery();
        AacRecovery();
        DuplicatePackets();
        ClearAndDispose();
    }

    private static AudioFormat Pcm(int channels = 2) => new(AudioCodec.Pcm16, 48000, channels, 480, 0,
        Epoch: 7, ChannelMask: channels switch { 8 => 0x63f, 6 => 0x3f, 1 => 4, _ => 3 });

    private static byte[] Packet(int channels = 2, uint sequence = 0, bool segment = false, short value = 1000)
    {
        short[] samples = Enumerable.Repeat(value, 480 * channels).ToArray();
        byte[] bytes = new byte[samples.Length * 2];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        return AudioMessage.SerializePackets(new(7, sequence, segment, [bytes]));
    }

    private static void StartupUnavailable()
    {
        var devices = new FakeEndpoints { Available = false };
        var clock = new Clock();
        using var player = ViewerAudioPlayback.TryCreate(null, devices, clock);
        Check(player.MaximumChannels == 2 && devices.Outputs.Count == 0,
            "startup without an output retains a recoverable player and advertises stereo");
        player.Receive(AudioMessage.SerializeFormat(Pcm()), false);
        for (uint i = 0; i < 100; i++) player.Receive(Packet(sequence: i), false);
        Check(devices.Opened.Count == 1, "unavailable outputs have bounded retries while packets arrive");
        devices.Available = true;
        clock.Advance();
        player.Receive(Packet(sequence: 100), false);
        Check(devices.Outputs.Count == 1 && devices.Last.PlayCount == 1 && devices.Last.TakeBuffered().Length == 1920,
            "startup endpoint recovery resumes from live packets without another format announcement");
    }

    private static void DefaultChangesAndMute()
    {
        var devices = new FakeEndpoints();
        var clock = new Clock();
        using var player = ViewerAudioPlayback.TryCreate(null, devices, clock);
        player.Receive(AudioMessage.SerializeFormat(Pcm()), false);
        player.Receive(Packet(), false);
        var previous = devices.Last;
        devices.DefaultId = "second";
        clock.Advance();
        player.Receive(Packet(sequence: 1), true);
        Check(previous.Disposed && devices.Last.Id == "second" && devices.Last.PlayCount == 0 && devices.Last.TakeBuffered().Length == 0,
            "following a new Windows default disposes old queued audio and preserves mute");
        using (AudioCaptureGuard.Acquire("third"))
        {
            devices.DefaultId = "third";
            clock.Advance();
            player.Receive(Packet(sequence: 2), false);
            Check(devices.Last.Id == "third" && devices.Last.PlayCount == 0 && devices.Last.TakeBuffered().Length == 0,
                "a new default under loopback capture remains silent after device recovery");
        }
        player.Receive(Packet(sequence: 3), false);
        Check(devices.Last.PlayCount == 1 && devices.Last.TakeBuffered().Length == 1920,
            "playback resumes with fresh data after mute and the feedback guard are released");
    }

    private static void ExplicitSelection()
    {
        var devices = new FakeEndpoints();
        var clock = new Clock();
        using var player = ViewerAudioPlayback.TryCreate("selected", devices, clock);
        player.Receive(AudioMessage.SerializeFormat(Pcm()), false);
        player.Receive(Packet(), false);
        var original = devices.Last;
        devices.DefaultId = "other-speaker";
        clock.Advance();
        player.Receive(Packet(sequence: 1), false);
        Check(ReferenceEquals(original, devices.Last) && !original.Disposed,
            "an explicit output remains selected when the Windows default changes");
        devices.Available = false;
        clock.Advance();
        player.Receive(Packet(sequence: 2), false);
        Check(original.Disposed && devices.Opened.All(id => id == "selected"),
            "an unplugged explicit output pauses without opening the default speaker");
        devices.Available = true;
        clock.Advance();
        player.Receive(Packet(sequence: 3), false);
        Check(devices.Last.Id == "selected" && devices.Last.PlayCount == 1 && devices.Last.TakeBuffered().Length == 1920,
            "an explicit output recovers when that endpoint becomes available again");
        devices.WrongId = true;
        clock.Advance();
        player.Receive(Packet(sequence: 4), false);
        Check(devices.Last.Disposed, "an endpoint provider returning a different ID fails closed for an explicit output");
    }

    private static void OutputFailure()
    {
        var devices = new FakeEndpoints();
        var clock = new Clock();
        using var player = ViewerAudioPlayback.TryCreate(null, devices, clock);
        player.Receive(AudioMessage.SerializeFormat(Pcm()), false);
        devices.Last.ThrowOnPlay = true;
        player.Receive(Packet(), false);
        Check(devices.Last.Disposed, "a playback exception releases the failed output");
        clock.Advance();
        player.Receive(Packet(sequence: 1), false);
        Check(!devices.Last.Disposed && devices.Last.PlayCount == 1 && devices.Last.TakeBuffered().Length == 1920,
            "a synchronous output failure can recover without reconnecting the stream");
        var previous = devices.Last;
        previous.Failed = true;
        clock.Advance();
        player.Receive(Packet(sequence: 2), false);
        Check(previous.Disposed && devices.Last != previous && devices.Last.TakeBuffered().Length == 1920,
            "an asynchronous playback stopped error reopens the output and drops stale queued audio");
        devices.ThrowOnCreate = true;
        devices.DefaultId = "replacement";
        clock.Advance();
        player.Receive(Packet(sequence: 3), false);
        Check(devices.Last.Disposed, "temporary initialization failure leaves playback paused");
        devices.ThrowOnCreate = false;
        clock.Advance();
        player.Receive(Packet(sequence: 4), false);
        Check(devices.Last.Id == "replacement" && devices.Last.PlayCount == 1,
            "failed endpoint initialization is retried while the session stays connected");
    }

    private static void ChannelLayouts()
    {
        foreach (int channels in new[] { 6, 8 })
        {
            var devices = new FakeEndpoints { Layout = new(channels, channels == 6 ? 0x3f : 0x63f) };
            var clock = new Clock();
            using var player = ViewerAudioPlayback.TryCreate(null, devices, clock);
            Check(player.MaximumChannels == channels, "startup negotiation sees the selected endpoint channel capacity");
            player.Receive(AudioMessage.SerializeFormat(Pcm(channels)), false);
            player.Receive(Packet(channels), false);
            Check(devices.Last.Source.WaveFormat.Channels == channels && devices.Last.TakeBuffered().Length == 480 * channels * 2,
                "surround playback retains the negotiated speaker layout");
            devices.Layout = AudioPcmLayout.Stereo;
            clock.Advance();
            player.Receive(Packet(channels, sequence: 1), false);
            var bytes = devices.Last.TakeBuffered();
            Check(devices.Last.Source.WaveFormat.Channels == 2 && bytes.Length == 1920 &&
                MemoryMarshal.Cast<byte, short>(bytes).ToArray().All(sample => sample == 1000),
                "replacing a surround endpoint with stereo applies the bounded PCM downmix without another announcement");
            devices.Layout = new(channels, channels == 6 ? 0x3f : 0x63f);
            devices.RejectSurround = true;
            clock.Advance();
            player.Receive(Packet(channels, sequence: 2), false);
            Check(devices.Last.Source.WaveFormat.Channels == 2 && devices.Last.TakeBuffered().Length == 1920,
                "a shared engine rejecting the negotiated surround layout falls back to stereo on the same endpoint");
            devices.RejectSurround = false;
            devices.DefaultId = "surround-restored";
            clock.Advance();
            player.Receive(Packet(channels, sequence: 3), false);
            Check(devices.Last.Source.WaveFormat.Channels == channels && devices.Last.TakeBuffered().Length == 480 * channels * 2,
                "a later surround endpoint restores the negotiated layout");
        }
    }

    private static void ClearAndDispose()
    {
        var devices = new FakeEndpoints();
        var clock = new Clock();
        var player = ViewerAudioPlayback.TryCreate(null, devices, clock);
        player.Receive(AudioMessage.SerializeFormat(Pcm()), false);
        player.Receive(Packet(), false);
        player.Clear();
        clock.Advance();
        player.Receive(Packet(sequence: 1), false);
        Check(devices.Last.TakeBuffered().Length == 0, "clearing a stream discards format and queued audio");
        player.Dispose();
        player.Dispose();
        int opened = devices.Opened.Count;
        clock.Advance();
        player.Receive(AudioMessage.SerializeFormat(Pcm()), false);
        player.Receive(Packet(), false);
        Check(devices.Last.Disposed && devices.Opened.Count == opened,
            "disposed players ignore future format and packet messages and release their output exactly once");
    }

    private static void DuplicatePackets()
    {
        var devices = new FakeEndpoints();
        using var player = ViewerAudioPlayback.TryCreate(null, devices, new Clock());
        player.Receive(AudioMessage.SerializeFormat(Pcm()), false);
        var packet = Packet(sequence: uint.MaxValue, segment: true);
        player.Receive(packet, false);
        player.Receive(AudioMessage.SerializeFormat(Pcm()), false);
        player.Receive(packet, false);
        byte[] pcm = AudioMessage.Parse(packet)!.Packets!.Packets[0];
        player.Receive(AudioMessage.SerializePackets(new(7, uint.MaxValue, true, [pcm, pcm])), false);
        Check(devices.Last.TakeBuffered().Length == 3840, "a repeated format and overlapping packet group preserve each frame once across wrap");
        player.Receive(Packet(sequence: 0), false);
        Check(devices.Last.TakeBuffered().Length == 0, "a duplicate cannot replay after the buffer drains");
    }

    private static void AacRecovery()
    {
        using var encoder = new FdkAacEncoder();
        var format = new AudioFormat(AudioCodec.AacEld, 48000, 2, encoder.FramesPerPacket,
            encoder.PrimingFrames, 128000, 7, encoder.Cookie, "synthetic");
        var packets = new List<byte[]>();
        var samples = Enumerable.Repeat((short)1000, encoder.FramesPerPacket * 2).ToArray();
        for (int i = 0; i < 12; i++)
            if (encoder.Encode(samples) is { } packet) packets.Add(packet);
        Check(packets.Count >= 8, "synthetic AAC encoder produces independent recovery fixture packets");
        var devices = new FakeEndpoints();
        var clock = new Clock();
        using var player = ViewerAudioPlayback.TryCreate(null, devices, clock);
        player.Receive(AudioMessage.SerializeFormat(format), false);
        player.Receive(AudioMessage.SerializePackets(new(7, 0, true, packets.ToArray())), false);
        player.Receive(AudioMessage.SerializeFormat(format), false);
        Check(devices.Last.TakeBuffered().Length == (encoder.FramesPerPacket * packets.Count - encoder.PrimingFrames) * 4,
            "AAC playback applies segment priming before output recovery");
        var previous = devices.Last;
        previous.Failed = true;
        clock.Advance();
        player.Receive(AudioMessage.SerializePackets(new(7, (uint)packets.Count, false, [packets[^1]])), false);
        Check(previous.Disposed && devices.Last.PlayCount == 0 && devices.Last.TakeBuffered().Length == 0,
            "AAC recovery decodes a warm-up packet without playing incomplete audio");
        player.Receive(AudioMessage.SerializePackets(new(7, (uint)packets.Count + 1, false, [packets[^1]])), false);
        var recovered = devices.Last.TakeBuffered();
        Check(devices.Last.PlayCount == 1 && recovered.Length == encoder.FramesPerPacket * 4 &&
            BitConverter.ToInt32(recovered) == 0 && recovered.Skip(960).Any(value => value != 0),
            "AAC output resumes with a stereo fade and a full packet after warm-up");
    }

    private static void MonoRecovery()
    {
        var devices = new FakeEndpoints { Available = false };
        var clock = new Clock();
        using var player = ViewerAudioPlayback.TryCreate("selected", devices, clock);
        player.Receive(AudioMessage.SerializeFormat(Pcm(1)), false);
        Check(devices.Opened.SequenceEqual(new[] { "selected" }),
            "an unavailable explicitly selected startup endpoint never falls back to a different output");
        devices.Available = true;
        clock.Advance();
        player.Receive(Packet(1, value: 1234), false);
        var bytes = devices.Last.TakeBuffered();
        Check(bytes.Length == 1920 && MemoryMarshal.Cast<byte, short>(bytes).ToArray().All(value => value == 1234),
            "mono recovery preserves duplicated left and right playback samples");
    }

    private sealed class Clock : TimeProvider
    {
        private long timestamp;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => timestamp;
        internal void Advance() => timestamp += 1000;
    }

    private sealed class FakeEndpoints : IViewerAudioEndpoints
    {
        internal bool Available = true, WrongId, ThrowOnCreate, RejectSurround;
        internal string DefaultId = "first";
        internal AudioPcmLayout Layout = AudioPcmLayout.Stereo;
        internal readonly List<string?> Opened = [];
        internal readonly List<FakeOutput> Outputs = [];
        internal FakeOutput Last => Outputs[^1];
        public IViewerAudioEndpoint Open(string? selectedId)
        {
            Opened.Add(selectedId);
            if (!Available) throw new InvalidOperationException("Synthetic output unavailable.");
            return new Endpoint(this, WrongId ? "unexpected" : selectedId ?? DefaultId, Layout);
        }

        private sealed class Endpoint(FakeEndpoints owner, string id, AudioPcmLayout layout) : IViewerAudioEndpoint
        {
            public string Id => id;
            public AudioPcmLayout Layout => layout;
            public IViewerAudioOutput CreateOutput(IWaveProvider source)
            {
                if (owner.ThrowOnCreate || (owner.RejectSurround && source.WaveFormat.Channels > 2))
                    throw new InvalidOperationException("Synthetic output initialization failure.");
                var output = new FakeOutput(id, source);
                owner.Outputs.Add(output);
                return output;
            }
            public void Dispose() { }
        }
    }

    private sealed class FakeOutput(string id, IWaveProvider source) : IViewerAudioOutput
    {
        internal string Id => id;
        internal IWaveProvider Source => source;
        internal int PlayCount;
        internal bool Disposed, ThrowOnPlay;
        public bool Failed { get; set; }
        public PlaybackState PlaybackState { get; private set; }
        public void Play()
        {
            if (ThrowOnPlay) throw new InvalidOperationException("Synthetic playback failure.");
            PlayCount++;
            PlaybackState = PlaybackState.Playing;
        }
        public void Stop() => PlaybackState = PlaybackState.Stopped;
        public void Dispose()
        {
            Check(!Disposed, "each output is disposed once");
            Disposed = true;
        }
        internal byte[] TakeBuffered()
        {
            var buffer = (BufferedWaveProvider)source;
            Check(buffer.BufferLength == source.WaveFormat.AverageBytesPerSecond * 150 / 1000,
                "audio playback keeps a 150 ms buffer across channel layouts");
            var bytes = new byte[buffer.BufferedBytes];
            source.Read(bytes, 0, bytes.Length);
            return bytes;
        }
    }
}
