using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using Sill.Windows.Video;

namespace Sill.Windows.Viewer;

// One recording worker owns each writer. Timestamps are seconds from the part's start.
// Matroska carries the received access units and their durations to the MP4 muxer.
internal sealed class RecordingMovieWriter : IAsyncDisposable
{
    private readonly Process process;
    private readonly FileStream output;
    private readonly Task copyOutput;
    private readonly Task<string> diagnostics;
    private readonly CancellationTokenSource outputLifetime = new();
    private readonly HevcConfiguration? hevc;
    private readonly bool includeAudio;
    private byte[]? pendingVideo;
    private bool pendingKeyframe;
    private long pendingTimestamp = -1;
    private long previousVideoTimestamp = -1;
    private long audioFrames;
    private bool finished;
    private bool disposed;
    private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(10);
    private static readonly byte[] Silence = new byte[4800 * 4];

    internal string OutputPath { get; }

    private RecordingMovieWriter(Process process, FileStream output, string path,
        HevcConfiguration? hevc, bool includeAudio)
    {
        this.process = process;
        this.output = output;
        this.hevc = hevc;
        this.includeAudio = includeAudio;
        OutputPath = path;
        copyOutput = CopyOutputAsync();
        diagnostics = ReadDiagnosticsAsync();
    }

    internal static async Task<RecordingMovieWriter> StartAsync(string ffmpeg, string path,
        byte[] configuration, bool includeAudio, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        bool av1 = Av1Ivf.IsConfiguration(configuration);
        var hevc = av1 ? null : HevcConfiguration.Parse(configuration);
        if (!av1 && hevc is null) throw new InvalidDataException("The recording video configuration is invalid.");
        byte[] header = CreateHeader(configuration, hevc, includeAudio);
        string fullPath = Path.GetFullPath(path);
        // Retain the exclusively created handle. FFmpeg writes to stdout, avoiding an overwrite race.
        // Disable managed buffering so committed fragments remain readable through the OS file cache.
        var file = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
            bufferSize: 1, FileOptions.Asynchronous);
        Process? process = null;
        RecordingMovieWriter? writer = null;
        try
        {
            var start = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            string[] arguments = ["-hide_banner", "-loglevel", "error", "-nostdin", "-fflags", "+genpts",
                "-probesize", "32768", "-analyzeduration", "0", "-f", "matroska", "-i", "pipe:0",
                "-map", "0:v:0", "-c:v", "copy", "-fps_mode", "passthrough"];
            foreach (string argument in arguments) start.ArgumentList.Add(argument);
            if (hevc is not null) { start.ArgumentList.Add("-tag:v"); start.ArgumentList.Add("hvc1"); }
            if (includeAudio)
                foreach (string argument in new[] { "-map", "0:a:0", "-c:a", "aac", "-profile:a", "aac_low", "-b:a", "192k", "-ar", "48000", "-ac", "2" })
                    start.ArgumentList.Add(argument);
            foreach (string argument in new[] { "-avoid_negative_ts", "disabled", "-max_interleave_delta", "1000000",
                "-movflags", "+frag_keyframe+empty_moov+default_base_moof", "-frag_duration", "1000000", "-flush_packets", "1", "-f", "mp4", "pipe:1" })
                start.ArgumentList.Add(argument);
            process = Process.Start(start) ?? throw new IOException("The movie muxer could not start.");
            writer = new(process, file, fullPath, hevc, includeAudio);
            await writer.WriteInputAsync(header, ct).ConfigureAwait(false);
            return writer;
        }
        catch
        {
            if (writer is not null) await writer.DisposeAsync().ConfigureAwait(false);
            else { process?.Dispose(); await file.DisposeAsync().ConfigureAwait(false); }
            // An empty reservation has no recoverable media.
            if (File.Exists(fullPath) && new FileInfo(fullPath).Length == 0) File.Delete(fullPath);
            throw;
        }
    }

    // The caller keeps payload unchanged until the next video write or CompleteAsync finishes.
    // The recording session supplies an owned receive-buffer copy before playback rewrites it.
    internal async Task WriteVideoAsync(byte[] payload, bool keyframe, double timestamp, CancellationToken ct = default)
    {
        CheckOpen();
        long time = Microseconds(timestamp);
        if (time <= pendingTimestamp) throw new InvalidDataException("Recording video timestamps must increase.");
        if (pendingTimestamp < 0 && !keyframe) throw new InvalidDataException("A recording must start with a video keyframe.");
        byte[] frame;
        if (hevc is not null)
        {
            if (payload.Length > HevcAnnexBReader.MaximumAccessUnitBytes || !hevc.IsFrame(payload, keyframe))
                throw new InvalidDataException("The recording HEVC frame is invalid.");
            if (hevc.PrefixSize == 4) frame = payload;
            else
            {
                hevc.TryReadFrame(payload, keyframe, out var annexB);
                frame = LengthPrefixed(annexB);
            }
        }
        else
        {
            if (!Av1Ivf.IsFrame(payload)) throw new InvalidDataException("The recording AV1 frame is invalid.");
            frame = payload.AsSpan(12).ToArray();
        }
        if (pendingVideo is not null)
            await WriteBlockAsync(1, pendingVideo, pendingTimestamp, time - pendingTimestamp, pendingKeyframe, ct).ConfigureAwait(false);
        pendingVideo = frame;
        pendingKeyframe = keyframe;
        pendingTimestamp = time;
    }

    internal async Task WriteAudioAsync(ReadOnlyMemory<byte> pcm, double timestamp, CancellationToken ct = default)
    {
        CheckOpen();
        if (!includeAudio) throw new InvalidOperationException("This recording has no audio track.");
        if (pcm.Length == 0 || pcm.Length % 4 != 0 || pcm.Length > 48000 * 4)
            throw new InvalidDataException("Recording audio must contain at most one second of stereo signed 16-bit PCM.");
        long start = AudioFrame(timestamp);
        if (start < audioFrames) throw new InvalidDataException("Recording audio timestamps must increase without overlap.");
        await FillAudioAsync(start, ct).ConfigureAwait(false);
        await WritePcmAsync(pcm, ct).ConfigureAwait(false);
    }

    internal async Task CompleteAsync(double endTimestamp, CancellationToken ct = default)
    {
        CheckOpen();
        long end = Microseconds(endTimestamp);
        if (pendingVideo is null) throw new InvalidOperationException("The recording contains no video.");
        if (end <= pendingTimestamp) throw new InvalidDataException("The recording end must follow the last video timestamp.");
        await WriteBlockAsync(1, pendingVideo, pendingTimestamp, end - pendingTimestamp, pendingKeyframe, ct).ConfigureAwait(false);
        pendingVideo = null;
        if (includeAudio) await FillAudioAsync(AudioFrame(endTimestamp), ct).ConfigureAwait(false);
        finished = true;
        process.StandardInput.Close();
        try
        {
            await process.WaitForExitAsync(ct).WaitAsync(IoTimeout, ct).ConfigureAwait(false);
            await copyOutput.WaitAsync(IoTimeout, ct).ConfigureAwait(false);
            string error = await diagnostics.WaitAsync(IoTimeout, ct).ConfigureAwait(false);
            if (process.ExitCode != 0) throw new IOException("The movie muxer could not finish the recording. " + error);
            if (output.Length == 0) throw new IOException("The movie muxer produced an empty recording.");
            await output.FlushAsync(ct).WaitAsync(IoTimeout, ct).ConfigureAwait(false);
        }
        catch
        {
            await StopProcessAsync().ConfigureAwait(false);
            throw;
        }
    }

    // The caller advances this boundary only after allowing for late audio packets.
    internal Task AdvanceSilenceAsync(double timestamp, CancellationToken ct = default)
    {
        CheckOpen();
        long target = AudioFrame(timestamp);
        return includeAudio ? FillAudioAsync(target, ct) : Task.CompletedTask;
    }

    private async Task FillAudioAsync(long target, CancellationToken ct)
    {
        while (audioFrames < target)
        {
            int frames = (int)Math.Min(Silence.Length / 4, target - audioFrames);
            await WritePcmAsync(Silence.AsMemory(0, frames * 4), ct).ConfigureAwait(false);
        }
    }

    private async Task WritePcmAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct)
    {
        long time = checked(audioFrames / 48000 * 1_000_000 + audioFrames % 48000 * 1_000_000 / 48000);
        long frames = pcm.Length / 4;
        await WriteBlockAsync(2, pcm, time, frames * 1_000_000 / 48000, true, ct).ConfigureAwait(false);
        audioFrames = checked(audioFrames + frames);
    }

    private async Task WriteBlockAsync(int track, ReadOnlyMemory<byte> bytes, long timestamp, long duration,
        bool keyframe, CancellationToken ct)
    {
        // A cluster per block avoids signed 16-bit relative timecode overflow across long still frames.
        byte[] prefix = Join(UIntElement(0xe7, (ulong)timestamp));
        byte[] blockHeader = [(byte)(0x80 | track), 0, 0, 0];
        byte[] references = [];
        if (!keyframe)
        {
            if (previousVideoTimestamp < 0) throw new InvalidDataException("A dependent recording frame has no preceding frame.");
            byte[] relativeTime = new byte[8];
            BinaryPrimitives.WriteInt64BigEndian(relativeTime, previousVideoTimestamp - timestamp);
            references = Element(0xfb, relativeTime);
        }
        byte[] durationElement = UIntElement(0x9b, (ulong)Math.Max(1, duration));
        int blockLength = blockHeader.Length + bytes.Length;
        byte[] blockElement = ElementHeader(0xa1, blockLength);
        byte[] groupHeader = ElementHeader(0xa0, blockElement.Length + blockLength + durationElement.Length + references.Length);
        byte[] clusterHeader = ElementHeader(0x1f43b675, prefix.Length + groupHeader.Length + blockElement.Length + blockLength + durationElement.Length + references.Length);
        await WriteInputAsync(Join(clusterHeader, prefix, groupHeader, blockElement, blockHeader), ct).ConfigureAwait(false);
        await WriteInputAsync(bytes, ct).ConfigureAwait(false);
        await WriteInputAsync(Join(durationElement, references), ct).ConfigureAwait(false);
        if (track == 1) previousVideoTimestamp = timestamp;
    }

    private async Task WriteInputAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        if (copyOutput.IsFaulted) await copyOutput.ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(IoTimeout);
        try { await process.StandardInput.BaseStream.WriteAsync(bytes, timeout.Token).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or OperationCanceledException)
        {
            await StopProcessAsync().ConfigureAwait(false);
            throw new IOException("The movie muxer stopped accepting recording data.", error);
        }
    }

    private async Task CopyOutputAsync()
    {
        byte[] buffer = new byte[65536];
        while (true)
        {
            int count = await process.StandardOutput.BaseStream.ReadAsync(buffer, outputLifetime.Token).ConfigureAwait(false);
            if (count == 0) break;
            await output.WriteAsync(buffer.AsMemory(0, count), outputLifetime.Token).ConfigureAwait(false);
        }
    }

    private async Task<string> ReadDiagnosticsAsync()
    {
        char[] buffer = new char[2048];
        var text = new StringBuilder();
        while (true)
        {
            int count = await process.StandardError.ReadAsync(buffer).ConfigureAwait(false);
            if (count == 0) return text.ToString().Trim();
            if (text.Length < 8192) text.Append(buffer, 0, Math.Min(count, 8192 - text.Length));
        }
    }

    private void CheckOpen()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (finished) throw new InvalidOperationException("The recording has already finished.");
    }

    private static long Microseconds(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0 || seconds > TimeSpan.MaxValue.TotalSeconds)
            throw new ArgumentOutOfRangeException(nameof(seconds));
        return checked((long)Math.Round(seconds * 1_000_000));
    }

    private static long AudioFrame(double seconds) => checked((long)Math.Round(Microseconds(seconds) * (48000d / 1_000_000)));

    private async Task StopProcessAsync()
    {
        try { process.StandardInput.Close(); } catch (IOException) { }
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        await StopProcessAsync().ConfigureAwait(false);
        try { await Task.WhenAll(copyOutput, diagnostics).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or TimeoutException or ObjectDisposedException) { }
        await outputLifetime.CancelAsync().ConfigureAwait(false);
        process.Dispose();
        bool removeOutput = output.Length == 0 || previousVideoTimestamp < 0;
        await output.DisposeAsync().ConfigureAwait(false);
        outputLifetime.Dispose();
        if (removeOutput && File.Exists(OutputPath)) File.Delete(OutputPath);
    }

    private static byte[] CreateHeader(byte[] configuration, HevcConfiguration? hevc, bool audio)
    {
        int width, height;
        byte[] codecPrivate;
        if (hevc is null)
        {
            width = BinaryPrimitives.ReadUInt16LittleEndian(configuration.AsSpan(20));
            height = BinaryPrimitives.ReadUInt16LittleEndian(configuration.AsSpan(22));
            codecPrivate = [];
        }
        else
        {
            var sets = ParameterSets(configuration);
            byte[] sps = sets.First(n => ((n[0] >> 1) & 63) == 33);
            var picture = HlgVideoFormat.ReadPictureInfo(sps) ?? throw new InvalidDataException("The recording SPS dimensions are invalid.");
            width = picture.Width; height = picture.Height;
            codecPrivate = Element(0x63a2, HevcDecoderConfiguration(sets, sps, picture));
        }
        byte[] colour = hevc?.Hlg is not null ? Element(0x55b0, Join(UIntElement(0x55b1, 9), UIntElement(0x55b2, 10),
            UIntElement(0x55b9, 1), UIntElement(0x55ba, 18), UIntElement(0x55bb, 9))) : [];
        byte[] video = Element(0xae, Join(UIntElement(0xd7, 1), UIntElement(0x73c5, 1), UIntElement(0x83, 1),
            UIntElement(0x9c, 0), Element(0x86, Encoding.ASCII.GetBytes(hevc is null ? "V_AV1" : "V_MPEGH/ISO/HEVC")),
            codecPrivate, Element(0xe0, Join(UIntElement(0xb0, (ulong)width), UIntElement(0xba, (ulong)height), colour))));
        byte[] sound = audio ? Element(0xae, Join(UIntElement(0xd7, 2), UIntElement(0x73c5, 2), UIntElement(0x83, 2), UIntElement(0x9c, 0),
            Element(0x86, "A_PCM/INT/LIT"u8.ToArray()), Element(0xe1, Join(Element(0xb5, FloatBytes(48000)), UIntElement(0x9f, 2), UIntElement(0x6264, 16))))) : [];
        return Join(Element(0x1a45dfa3, Join(UIntElement(0x4286, 1), UIntElement(0x42f7, 1), UIntElement(0x42f2, 4), UIntElement(0x42f3, 8),
            Element(0x4282, "matroska"u8.ToArray()), UIntElement(0x4287, 4), UIntElement(0x4285, 2))),
            [0x18, 0x53, 0x80, 0x67, 0x01, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff],
            Element(0x1549a966, Join(UIntElement(0x2ad7b1, 1000), Element(0x4d80, "Sill"u8.ToArray()), Element(0x5741, "Sill"u8.ToArray()))),
            Element(0x1654ae6b, Join(video, sound)));
    }

    private static List<byte[]> ParameterSets(byte[] configuration)
    {
        List<byte[]> result = [];
        for (int offset = 2; offset < configuration.Length;)
        {
            int count = BinaryPrimitives.ReadUInt16BigEndian(configuration.AsSpan(offset));
            offset += 2;
            result.Add(configuration.AsSpan(offset, count).ToArray());
            offset += count;
        }
        return result;
    }

    private static byte[] HevcDecoderConfiguration(List<byte[]> sets, byte[] sps, VideoPictureInfo picture)
    {
        List<byte> rbsp = [];
        int zeros = 0;
        foreach (byte value in sps.AsSpan(2))
        {
            if (zeros == 2 && value == 3) { zeros = 0; continue; }
            rbsp.Add(value);
            zeros = value == 0 ? zeros + 1 : 0;
        }
        if (rbsp.Count < 13) throw new InvalidDataException("The recording SPS profile is invalid.");
        byte[] header = new byte[23];
        header[0] = 1;
        rbsp.CopyTo(1, header, 1, 12);
        header[13] = 0xf0; header[15] = 0xfc;
        header[16] = (byte)(0xfc | (picture.Chroma444 ? 3 : 1));
        header[17] = header[18] = (byte)(0xf8 | (picture.BitDepth - 8));
        header[21] = (byte)(((sps[2] >> 1 & 7) + 1) << 3 | (sps[2] & 1) << 2 | 3);
        header[22] = 3;
        using var result = new MemoryStream();
        result.Write(header);
        foreach (int type in new[] { 32, 33, 34 })
        {
            var matching = sets.Where(n => ((n[0] >> 1) & 63) == type).ToArray();
            result.WriteByte((byte)(0x80 | type));
            result.Write([(byte)(matching.Length >> 8), (byte)matching.Length]);
            foreach (var nal in matching)
            {
                result.Write([(byte)(nal.Length >> 8), (byte)nal.Length]);
                result.Write(nal);
            }
        }
        return result.ToArray();
    }

    private static byte[] LengthPrefixed(byte[] annexB)
    {
        int start = 0;
        for (int index = 4; index <= annexB.Length; index++)
        {
            if (index != annexB.Length && !(index + 4 <= annexB.Length && BinaryPrimitives.ReadUInt32BigEndian(annexB.AsSpan(index)) == 1)) continue;
            BinaryPrimitives.WriteInt32BigEndian(annexB.AsSpan(start), index - start - 4);
            start = index;
            index += 3;
        }
        return annexB;
    }

    private static byte[] FloatBytes(double value)
    {
        byte[] bytes = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, BitConverter.DoubleToInt64Bits(value));
        return bytes;
    }

    private static byte[] UIntElement(uint id, ulong value)
    {
        int count = 1;
        while (count < 8 && value >> (count * 8) != 0) count++;
        byte[] bytes = new byte[count];
        for (int i = count - 1; i >= 0; i--) { bytes[i] = (byte)value; value >>= 8; }
        return Element(id, bytes);
    }

    private static byte[] Element(uint id, byte[] bytes) => Join(ElementHeader(id, bytes.Length), bytes);

    private static byte[] ElementHeader(uint id, int length)
    {
        int idSize = id > 0xffffff ? 4 : id > 0xffff ? 3 : id > 0xff ? 2 : 1;
        int size = 1;
        while ((ulong)length >= (1UL << (7 * size)) - 1) size++;
        byte[] header = new byte[idSize + size];
        for (int i = idSize - 1; i >= 0; i--) { header[i] = (byte)id; id >>= 8; }
        ulong encoded = (uint)length | 1UL << (7 * size);
        for (int i = header.Length - 1; i >= idSize; i--) { header[i] = (byte)encoded; encoded >>= 8; }
        return header;
    }

    private static byte[] Join(params byte[][] arrays)
    {
        byte[] result = new byte[arrays.Sum(a => a.Length)];
        int offset = 0;
        foreach (var array in arrays) { array.CopyTo(result, offset); offset += array.Length; }
        return result;
    }
}
