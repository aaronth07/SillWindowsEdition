using System.Diagnostics;
using System.Text.Json;
using Sill.Windows.Protocol;
using Sill.Windows.Video;
using Sill.Windows.Viewer;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

// Synthetic encoded pictures exercise the recording session without an attached display.
internal static class RecordingTransitionsTests
{
    internal static async Task RunAsync(string ffmpeg, string? ffprobe = null)
    {
        if (ffprobe is not null && !File.Exists(ffprobe)) throw new FileNotFoundException("The specified FFprobe executable was not found.", ffprobe);
        ffprobe ??= Path.Combine(Path.GetDirectoryName(ffmpeg)!, "ffprobe.exe");
        if (!File.Exists(ffprobe)) ffprobe = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        var red = await Encode(ffmpeg, 640, 360, 240, 15, 15, ct);
        var blue = await Encode(ffmpeg, 320, 180, 15, 15, 240, ct);
        var green = await Encode(ffmpeg, 640, 360, 15, 240, 15, ct);
        var directory = Directory.CreateTempSubdirectory("sill-recording-transitions-");
        try
        {
            var clock = new ManualClock();
            await using (var session = new ViewerRecordingSession(ffmpeg, () => { }, _ => { }, clock, _ => 10_000_000_000))
            {
                var catalog = Catalog();
                session.UpdateCatalog(catalog);
                session.Start(directory.FullName, false);
                clock.Advance(3.1);
                SendFormat(session, red);
                SendFrame(session, red, 1000);
                await Wait(() => session.State.Phase == ViewerRecordingPhase.Recording, ct);
                clock.Advance(.3); SendFrame(session, red, 1000.3);
                session.UpdateCatalog(catalog with { Locked = true });
                clock.Advance(.2); SendFormat(session, green); SendFrame(session, green, 1000.5);
                session.UpdateCatalog(catalog with { OffConsole = true });
                clock.Advance(.2); SendFormat(session, green); SendFrame(session, green, 1000.7);
                session.UpdateCatalog(catalog);
                clock.Advance(.3); SendFormat(session, blue); SendFrame(session, blue, 1001);
                clock.Advance(.3); SendFrame(session, blue, 1001.3);
                clock.Advance(.3);
                await session.StopAsync().WaitAsync(ct);
                Check(session.State.Phase == ViewerRecordingPhase.Saved && session.State.Files.Count == 2,
                    "resolution transition writes two movies: " + session.State.Detail);
                await VerifyMovie(ffmpeg, ffprobe, session.State.Files[0], 640, 360, redDominant: true, ct);
                await VerifyMovie(ffmpeg, ffprobe, session.State.Files[1], 320, 180, redDominant: false, ct);
            }
            long space = 10_000_000_000;
            var diskClock = new ManualClock();
            await using (var session = new ViewerRecordingSession(ffmpeg, () => { }, _ => { }, diskClock, _ => Interlocked.Read(ref space)))
            {
                session.UpdateCatalog(Catalog());
                session.Start(directory.FullName, false);
                diskClock.Advance(3.1);
                SendFormat(session, red); SendFrame(session, red, 2000);
                await Wait(() => session.State.Phase == ViewerRecordingPhase.Recording, ct);
                diskClock.Advance(.2); SendFrame(session, red, 2000.2);
                Interlocked.Exchange(ref space, 1);
                diskClock.Advance(5.1); SendFrame(session, red, 2005.3);
                await Wait(() => session.State.Phase == ViewerRecordingPhase.Failed, ct);
                Check(session.State.Detail?.Contains("less than 1 GB") == true && session.State.Files.Count == 1,
                    "low space stops capture while retaining a movie");
                await VerifyMovie(ffmpeg, ffprobe, session.State.Files[0], 640, 360, redDominant: true, ct);
            }
            Console.WriteLine("PASS encoded resolution changes, locked/off-console suppression and playable low-space finalization.");
        }
        finally { directory.Delete(true); }
    }

    private static RemoteCatalog Catalog() => new("Fixture", [], null, null,
        Wire.Decode<JsonElement>(Wire.Encode(new SourceChoice(SourceKind.Desktop).ToWire())));

    private static void SendFormat(ViewerRecordingSession session, EncodedVideoFrame frame) =>
        session.Receive(new(MessageKind.ParameterSets, 0, false, frame.ParameterSets!));
    private static void SendFrame(ViewerRecordingSession session, EncodedVideoFrame frame, double timestamp) =>
        session.Receive(new(MessageKind.Frame, timestamp, true, frame.Payload));

    private static async Task<EncodedVideoFrame> Encode(string ffmpeg, int width, int height, byte red, byte green, byte blue, CancellationToken ct)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4) { pixels[i] = blue; pixels[i + 1] = green; pixels[i + 2] = red; pixels[i + 3] = 255; }
        await using var source = new FfmpegVideoSource(ffmpeg, new(CaptureTargetKind.Synthetic), new(width, height, 15, 2_000_000), pixels);
        using var finish = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var result = new TaskCompletionSource<EncodedVideoFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await source.RunAsync((frame, _) =>
            {
                if (frame.IsKeyframe && frame.ParameterSets is not null) { result.TrySetResult(frame); finish.Cancel(); }
                return ValueTask.CompletedTask;
            }, finish.Token);
        }
        catch (OperationCanceledException) when (finish.IsCancellationRequested && !ct.IsCancellationRequested) { }
        return await result.Task.WaitAsync(ct);
    }

    private static async Task VerifyMovie(string ffmpeg, string? ffprobe, string file, int width, int height, bool redDominant, CancellationToken ct)
    {
        if (ffprobe is not null)
        {
            var bytes = await Tool(ffprobe, ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height", "-of", "json", file], ct);
            using var document = JsonDocument.Parse(bytes);
            var video = document.RootElement.GetProperty("streams")[0];
            Check(video.GetProperty("width").GetInt32() == width && video.GetProperty("height").GetInt32() == height, "recording part dimensions");
        }
        else
        {
            var info = await Tool(ffmpeg, ["-hide_banner", "-i", file, "-frames:v", "1", "-f", "null", "-"], ct, diagnostics: true);
            Check(System.Text.Encoding.UTF8.GetString(info).Contains($"{width}x{height}"), "recording part dimensions");
        }
        var rgb = await Tool(ffmpeg, ["-v", "error", "-i", file, "-vf", "scale=1:1", "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1"], ct);
        Check(rgb.Length >= 3 && rgb.Length % 3 == 0, "recording part decodes");
        for (int i = 0; i < rgb.Length; i += 3)
            Check(redDominant ? rgb[i] > rgb[i + 1] + 70 && rgb[i] > rgb[i + 2] + 70 :
                rgb[i + 2] > rgb[i] + 70 && rgb[i + 2] > rgb[i + 1] + 70, "only permitted source colors appear in saved movie");
    }

    private static async Task<byte[]> Tool(string executable, string[] args, CancellationToken ct, bool diagnostics = false)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("Media tool could not start.");
        using var output = new MemoryStream();
        var reading = process.StandardOutput.BaseStream.CopyToAsync(output, ct);
        var errors = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.WaitForExitAsync(ct); await reading;
            var text = await errors;
            if (process.ExitCode != 0) throw new IOException("Media tool failed: " + text);
            return diagnostics ? System.Text.Encoding.UTF8.GetBytes(text) : output.ToArray();
        }
        finally { if (!process.HasExited) process.Kill(true); }
    }

    private static async Task Wait(Func<bool> condition, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        while (!condition()) await Task.Delay(20, timeout.Token);
    }

    private sealed class ManualClock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        internal void Advance(double seconds) => Interlocked.Add(ref ticks, (long)(seconds * 1000));
    }
}
