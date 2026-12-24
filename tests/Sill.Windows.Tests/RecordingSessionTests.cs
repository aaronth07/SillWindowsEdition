using Sill.Windows.Protocol;
using Sill.Windows.Viewer;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class RecordingSessionTests
{
    internal static async Task RunAsync()
    {
        Check(ViewerRecordingSession.SpaceWarning(4_000_000_000, 12_000_000)?.Contains("five minutes") == true &&
            ViewerRecordingSession.SpaceWarning(2_999_999_999, 0) is not null &&
            ViewerRecordingSession.SpaceWarning(4_000_000_000, 10_000_000) is null &&
            ViewerRecordingSession.SpaceWarning(null, 100_000_000) is null, "recording space warnings use free bytes and recent file growth");
        var timeline = new RecordingTimeline();
        timeline.Start(1000, 20, 20);
        Check(timeline.Video(1000, 20) == 0 && timeline.Video(1000, 20.01) is null, "recording drops duplicate picture stamps");
        Check(Math.Abs(timeline.Video(1000.5, 20.53)!.Value - .5) < .0001 &&
            Math.Abs(timeline.Audio(1000.51, 20.54) - .51) < .0001, "audio and video use one host clock");
        Check(Math.Abs(timeline.Audio(1000.8, 20.55) - .55) < .0001, "a fast host audio clock cannot write a quarter second into the future");
        double jumped = timeline.Video(5000, 21)!.Value;
        Check(jumped is > .9 and < 1.1 && timeline.End(25) is > 4.9 and < 5.1, "forward clock jump and final still duration");
        double first = timeline.Video(2000, 25.1)!.Value;
        double second = timeline.Video(2000.1, 25.2)!.Value;
        double third = timeline.Video(2000.2, 25.3)!.Value;
        Check(second > first && third > second && third < 5.5, "backward clock jump keeps monotonic presentation");

        var directory = Directory.CreateTempSubdirectory("sill-recording-state-");
        try
        {
            var clock = new ManualClock();
            int notices = 0, starts = 0, requests = 0;
            long space = 10_000_000_000;
            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await using var session = new ViewerRecordingSession("unused", () => Interlocked.Increment(ref requests),
                active =>
                {
                    if (active) Interlocked.Increment(ref starts);
                    Interlocked.Add(ref notices, active ? 1 : -1);
                }, clock, _ => space);
            var selected = new RemoteCatalog("Test", [], null, null, Wire.Decode<System.Text.Json.JsonElement>(
                Wire.Encode(new SourceChoice(SourceKind.Desktop).ToWire())));
            session.UpdateCatalog(selected with { OffConsole = true });
            try { session.Start(directory.FullName, true); throw new Exception("An unavailable source started recording."); }
            catch (InvalidOperationException) { }
            session.UpdateCatalog(selected);
            session.Start(directory.FullName, false);
            var stopping = session.StopAsync();
            await Task.WhenAll(stopping, session.StopAsync()).WaitAsync(ct.Token);
            Check(session.State.Phase == ViewerRecordingPhase.Idle && session.State.Files.Count == 0 && notices == 0 && starts == 0,
                "canceling countdown finishes both stop requests without a movie");
            space = 1;
            session.Start(directory.FullName, false);
            await Wait(() => session.State.Phase == ViewerRecordingPhase.Failed);
            Check(session.State.Detail?.Contains("1.5 GB") == true, "low free space is reported before opening a movie");
            space = 10_000_000_000;
            session.Start(directory.FullName, true);
            clock.Advance(3.1);
            await Wait(() => session.State.Phase == ViewerRecordingPhase.WaitingForKeyframe);
            clock.Advance(10.1);
            await Wait(() => session.State.Phase == ViewerRecordingPhase.Failed);
            Check(starts == 1 && notices == 0 && requests >= 1 && session.State.Detail?.Contains("keyframe") == true &&
                !Directory.EnumerateFiles(directory.FullName).Any(), "keyframe timeout leaves no empty output");
            async Task Wait(Func<bool> condition)
            {
                while (!condition()) await Task.Delay(15, ct.Token);
            }
        }
        finally { directory.Delete(recursive: true); }
        Console.WriteLine("PASS recording clock, still duration, view eligibility, countdown cancellation, storage limits and keyframe timeout.");
    }

    private sealed class ManualClock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        internal void Advance(double seconds) => Interlocked.Add(ref ticks, (long)(seconds * 1000));
    }
}
