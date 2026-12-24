using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Sill.Windows.Host;
using Sill.Windows.Video;

namespace Sill.Windows.Tests;

public static class VideoTests
{
    public static void Run()
    {
        CheckEncoderSelection();
        VideoFormatTests.Run();
        HostHdrTests.Run();
        Throws<ArgumentOutOfRangeException>(() => new VideoProfile(65, 64).Validate());
        new VideoProfile(Fps: 120).Validate();
        Throws<ArgumentOutOfRangeException>(() => new VideoProfile(Fps: 121).Validate());
        Throws<NotSupportedException>(() => new VideoProfile(DynamicRange: (VideoDynamicRange)99).Validate());
        var parser = new HevcAnnexBReader();
        var output = new List<EncodedVideoFrame>();
        void Emit(byte[] bytes, bool key, byte[]? parameters) => output.Add(new(bytes, key, 1, parameters));
        byte[] stream = [0, 0, 0, 1, 64, 1, 5, 0, 0, 1, 66, 1, 6, 0, 0, 1, 68, 1, 7, 0, 0, 1, 70, 1, 80, 0, 0, 1, 38, 1, 128, 9, 0, 0, 1, 70, 1, 80, 0, 0, 1, 2, 1, 128, 4];
        foreach (var b in stream) parser.Append([b], Emit);
        parser.Complete(Emit);
        Check(output.Count == 2 && output[0].IsKeyframe && !output[1].IsKeyframe, "fragmented access unit parsing");
        Check(output[0].ParameterSets!.SequenceEqual(new byte[] { 4, 3, 0, 3, 64, 1, 5, 0, 3, 66, 1, 6, 0, 3, 68, 1, 7 }), "upstream parameter set format");
        Check(output[0].Payload.SequenceEqual(new byte[] { 0, 0, 0, 4, 38, 1, 128, 9 }), "four-byte NAL lengths");
        Check(output[1].ParameterSets == null, "parameters accompany keyframes");
        byte[] tail = [0, 0, 3, 1, 6, 0, 2, 0, 0, 3, 0, 8];
        byte[] padded = [.. stream, .. tail, 0, 0, 0];
        foreach (int step in new[] { 1, 2, 3, 4, 9, 16, padded.Length })
        {
            var chunks = new HevcAnnexBReader();
            output.Clear();
            for (int offset = 0; offset < padded.Length; offset += step)
                chunks.Append(padded.AsSpan(offset, Math.Min(step, padded.Length - offset)), Emit);
            chunks.Complete(Emit);
            Check(output.Count == 2 && output[0].IsKeyframe && !output[1].IsKeyframe &&
                BinaryPrimitives.ReadInt32BigEndian(output[1].Payload) == 4 + tail.Length &&
                output[1].Payload.AsSpan(8).SequenceEqual(tail), "Annex B chunking preserves escaped zero runs");
        }
        Throws<InvalidDataException>(() => new HevcAnnexBReader().Append([1, 2, 3], Emit));
        Throws<InvalidDataException>(() => { var broken = new HevcAnnexBReader(); broken.Append([0, 0, 1, 128, 0, 0, 0, 1], Emit); });
        Throws<InvalidDataException>(() => { var missing = new HevcAnnexBReader(); missing.Append([0, 0, 1, 38, 1, 128, 9], Emit); missing.Complete(Emit); });
    }

    private static void CheckEncoderSelection()
    {
        foreach (var codec in new[] { VideoCodec.Hevc, VideoCodec.Av1 })
        {
            string prefix = codec == VideoCodec.Hevc ? "hevc_" : "av1_";
            string nv = prefix + "nvenc", intel = prefix + "qsv", amd = prefix + "amf";
            string software = codec == VideoCodec.Hevc ? "libx265" : "libaom-av1";
            string[] Select(string? last, int age = 0) => FfmpegVideoSource.EncoderCandidates(codec, true, last, age);
            Check(Select(null).SequenceEqual([nv, intel, amd, software]) &&
                Select(intel).SequenceEqual([intel, nv, amd, software]) &&
                Select(amd).SequenceEqual([amd, nv, intel, software]), "hardware selection preserves every alternative");
            Check(Select(software, 14_999).SequenceEqual([software, nv, intel, amd]) &&
                Select(software, 15_000).SequenceEqual(Select(null)) && Select(intel, 300_000).SequenceEqual(Select(null)) &&
                Select("unrecognized").SequenceEqual(Select(null)), "fallback avoids repeated failed probes and then retries hardware");
            Check(FfmpegVideoSource.EncoderCandidates(codec, false, nv, 1).SequenceEqual([software]),
                "explicit software preference overrides recent hardware");
            string Label(string name, bool hardware = true) => new RunningHostStream(1280, 720, 60, 10, Encoder: name).EncoderName(hardware);
            Check(Label(nv) == "NVIDIA NVENC" && Label(intel) == "Intel Quick Sync" && Label(amd) == "AMD AMF" &&
                Label(software) == "Software fallback" && Label(software, false) == "Software", "current stream shows the verified encoder");
        }
    }

    public static async Task RunFfmpegAsync(string path)
    {
        foreach (int depth in new[] { 8, 10 })
        {
            await using var av1 = new FfmpegVideoSource(path, new(CaptureTargetKind.Synthetic),
                new(Codec: VideoCodec.Av1, BitDepth: depth), tryHardware: true);
            foreach (string name in new[] { "av1_qsv", "av1_amf", "av1_nvenc", "libaom-av1" })
            {
                var args = av1.BuildEncoderStartInfo(name).ArgumentList;
                int index = args.IndexOf("-profile:v");
                Check(index >= 0 && args[index + 1] == (name is "av1_qsv" or "av1_amf" ? "main" : "0"),
                    $"AV1 Main profile for {name} at {depth} bits");
            }
        }
        await VideoFormatTests.RunFfmpegAsync(path);
        foreach (var range in new[] { VideoDynamicRange.Sdr, VideoDynamicRange.Hlg })
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var automatic = new FfmpegVideoSource(path, new(CaptureTargetKind.Synthetic),
                new(320, 180, 120, 2_000_000, range), tryHardware: true);
            int automaticFrames = 0;
            try
            {
                await automatic.RunAsync((frame, _) =>
                {
                    if (automaticFrames == 0)
                    {
                        Check(frame.IsKeyframe && frame.ParameterSets != null, "automatic encoder opens with configuration and keyframe");
                        var config = Sill.Windows.Viewer.HevcConfiguration.Parse(frame.ParameterSets!);
                        Check(config != null && !config.UnsupportedHdr && (config.Hlg != null) == (range == VideoDynamicRange.Hlg),
                            "automatic encoder sends the negotiated color metadata");
                    }
                    if (++automaticFrames == 12) deadline.Cancel();
                    return ValueTask.CompletedTask;
                }, deadline.Token);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            Check(automaticFrames >= 12, "automatic encoder produced a decodable GOP");
            Console.WriteLine($"PASS {range} 120 fps request, selected encoder {automatic.ActiveEncoder}.");
        }
        var capabilities = await FfmpegVideoSource.ProbeAsync(path);
        Check(capabilities.Available && capabilities.SoftwareHevc, "FFmpeg HEVC capability");
        var absent = await FfmpegVideoSource.ProbeAsync(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "ffmpeg.exe"));
        Check(!absent.Available, "missing FFmpeg diagnostic");
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            try { await FfmpegVideoSource.ProbeAsync(path, canceled.Token); throw new Exception("Canceled probe ran."); }
            catch (OperationCanceledException) { }
        }
        var before = MediaChildProcesses(path);
        if (OperatingSystem.IsWindows())
        {
            using var child = new Process { StartInfo = new(path) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true } };
            foreach (var arg in new[] { "-v", "error", "-re", "-f", "lavfi", "-i", "testsrc2=size=64x64:rate=1", "-f", "null", "-" }) child.StartInfo.ArgumentList.Add(arg);
            using var children = new ChildProcessJob();
            child.Start();
            var stdout = child.StandardOutput.ReadToEndAsync();
            var stderr = child.StandardError.ReadToEndAsync();
            try
            {
                children.Add(child);
                Check(!child.HasExited, "media child starts");
                children.Dispose();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Check(child.HasExited, "closing process job terminates media child");
            }
            finally
            {
                if (!child.HasExited) child.Kill(true);
                await child.WaitForExitAsync();
                await stdout;
                await stderr;
            }
        }
        await using (var canceledSource = new FfmpegVideoSource(path, new(CaptureTargetKind.Synthetic), new(320, 180, 15, 500_000)))
        {
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            try { await canceledSource.RunAsync((_, _) => throw new InvalidOperationException("Canceled capture returned a frame."), canceled.Token); throw new InvalidOperationException("Canceled capture ran."); }
            catch (OperationCanceledException) { }
        }
        await using (var startupSource = new FfmpegVideoSource(path, new(CaptureTargetKind.Synthetic), new(320, 180, 15, 500_000)))
        {
            using var canceled = new CancellationTokenSource(TimeSpan.FromMilliseconds(10));
            var clock = Stopwatch.StartNew();
            try { await startupSource.RunAsync((_, _) => ValueTask.CompletedTask, canceled.Token); }
            catch (OperationCanceledException) when (canceled.IsCancellationRequested) { }
            Check(clock.Elapsed < TimeSpan.FromSeconds(5), "encoder startup cancellation");
        }
        Check(!MediaChildProcesses(path).Except(before).Any(), "startup cancellation child cleanup");
        var frames = new List<EncodedVideoFrame>();
        await using (var source = new FfmpegVideoSource(path, new(CaptureTargetKind.Synthetic), new(320, 180, 15, 500_000)))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var keys = 0;
            try
            {
                await source.RunAsync((frame, token) =>
                {
                    frames.Add(frame);
                    if (frame.IsKeyframe) keys++;
                    if (frames.Count == 3) source.RequestKeyframe();
                    if (keys >= 2 && frames.Count >= 5) timeout.Cancel();
                    return ValueTask.CompletedTask;
                }, timeout.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
            Check(keys >= 2 && frames.Count >= 5, "synthetic encoding and requested keyframe");
        }
        Check(frames.All(f => f.Payload.Length > 4 && f.Timestamp > 0 && (f.IsKeyframe == (f.ParameterSets != null))), "frame metadata");
        Check(frames.Zip(frames.Skip(1)).All(pair => pair.First.Timestamp <= pair.Second.Timestamp), "monotonic timestamps");
        var folder = Path.Combine(Path.GetTempPath(), "sill-video-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var bitstream = Path.Combine(folder, "synthetic.hevc");
            await using (var output = File.Create(bitstream))
            {
                foreach (var frame in frames)
                {
                    if (frame.ParameterSets is { } parameters)
                    {
                        var pos = 2;
                        for (var i = 0; i < parameters[1]; i++)
                        {
                            var length = BinaryPrimitives.ReadUInt16BigEndian(parameters.AsSpan(pos));
                            pos += 2;
                            await output.WriteAsync(new byte[] { 0, 0, 0, 1 });
                            await output.WriteAsync(parameters.AsMemory(pos, length));
                            pos += length;
                        }
                    }
                    var offset = 0;
                    while (offset < frame.Payload.Length)
                    {
                        var length = BinaryPrimitives.ReadInt32BigEndian(frame.Payload.AsSpan(offset));
                        offset += 4;
                        await output.WriteAsync(new byte[] { 0, 0, 0, 1 });
                        await output.WriteAsync(frame.Payload.AsMemory(offset, length));
                        offset += length;
                    }
                }
            }
            using var decoder = new Process { StartInfo = new(path) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true } };
            foreach (var arg in new[] { "-v", "error", "-i", bitstream, "-f", "null", "-" }) decoder.StartInfo.ArgumentList.Add(arg);
            decoder.Start();
            var errors = decoder.StandardError.ReadToEndAsync();
            var stdout = decoder.StandardOutput.ReadToEndAsync();
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var registration = cancel.Token.Register(() => { try { decoder.Kill(true); } catch (InvalidOperationException) { } });
            await decoder.WaitForExitAsync(cancel.Token);
            Check(decoder.ExitCode == 0 && string.IsNullOrWhiteSpace(await errors), "upstream-formatted HEVC decoding");
            await stdout;
        }
        finally { Directory.Delete(folder, true); }
        Check(!MediaChildProcesses(path).Except(before).Any(), "encoder child process cleanup");
        await HostHdrTests.RunFfmpegAsync(path);
    }

    public static async Task RunNativeAsync(string ffmpegPath)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Native capture tests require Windows.");
        var ready = new TaskCompletionSource<(System.Windows.Forms.Form Target, System.Windows.Forms.Form Cover)>(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? uiError = null;
        var ui = new Thread(() =>
        {
            try
            {
                using var target = new System.Windows.Forms.Form { Text = "Sill capture test", FormBorderStyle = System.Windows.Forms.FormBorderStyle.None, StartPosition = System.Windows.Forms.FormStartPosition.Manual, Bounds = new System.Drawing.Rectangle(100, 100, 320, 180), BackColor = System.Drawing.Color.Red, ShowInTaskbar = false };
                using var cover = new System.Windows.Forms.Form { Text = "Sill occlusion test", FormBorderStyle = System.Windows.Forms.FormBorderStyle.None, StartPosition = System.Windows.Forms.FormStartPosition.Manual, Bounds = target.Bounds, BackColor = System.Drawing.Color.Blue, TopMost = true, ShowInTaskbar = false };
                target.Shown += (_, _) => { cover.Show(); target.Refresh(); cover.Refresh(); ready.SetResult((target, cover)); };
                System.Windows.Forms.Application.Run(target);
            }
            catch (Exception ex) { uiError = ex; ready.TrySetException(ex); }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        var forms = await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var handle = forms.Target.Handle;
        var sourceTarget = new CaptureTarget(CaptureTargetKind.Window, handle, (uint)Environment.ProcessId);
        var profile = new VideoProfile(320, 180, 15, 500_000);
        try
        {
            using (var worker = new Process { StartInfo = GdiCaptureWorker.CreateStartInfo(sourceTarget, profile) })
            {
                worker.Start();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var stop = timeout.Token.Register(() => { try { worker.Kill(true); } catch (InvalidOperationException) { } });
                var errors = worker.StandardError.ReadToEndAsync();
                try
                {
                    var pixels = new byte[320 * 180 * 4];
                    await worker.StandardOutput.BaseStream.ReadExactlyAsync(pixels, timeout.Token);
                    var middle = (90 * 320 + 160) * 4;
                    Check(pixels[middle + 2] > 200 && pixels[middle] < 30 && pixels[middle + 1] < 30, "occluded window uses its own image");
                }
                finally
                {
                    if (!worker.HasExited) worker.Kill(true);
                    await worker.WaitForExitAsync();
                    await errors;
                }
            }
            using (var rejected = new Process { StartInfo = GdiCaptureWorker.CreateStartInfo(sourceTarget with { ExpectedProcessId = uint.MaxValue }, profile) })
            {
                rejected.Start();
                var errors = rejected.StandardError.ReadToEndAsync();
                var output = rejected.StandardOutput.BaseStream.ReadByte();
                await rejected.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Check(rejected.ExitCode != 0 && output == -1 && (await errors).Contains("owner"), "window owner mismatch rejected");
            }
            var monitor = MonitorFromWindow(handle, 2);
            Check(monitor != 0, "test monitor is available");
            using (var worker = new Process { StartInfo = GdiCaptureWorker.CreateStartInfo(new(CaptureTargetKind.Monitor, monitor), profile) })
            {
                worker.Start();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var stop = timeout.Token.Register(() => { try { worker.Kill(true); } catch (InvalidOperationException) { } });
                var errors = worker.StandardError.ReadToEndAsync();
                try
                {
                    var pixels = new byte[320 * 180 * 4];
                    await worker.StandardOutput.BaseStream.ReadExactlyAsync(pixels, timeout.Token);
                    Check(pixels.Any(b => b != 0), "monitor capture produces pixels");
                }
                finally
                {
                    if (!worker.HasExited) worker.Kill(true);
                    await worker.WaitForExitAsync();
                    await errors;
                }
            }
            var before = MediaChildProcesses(ffmpegPath);
            await using (var source = new FfmpegVideoSource(ffmpegPath, sourceTarget, profile))
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var count = 0;
                try { await source.RunAsync((frame, _) => { count++; timeout.Cancel(); return ValueTask.CompletedTask; }, timeout.Token); }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
                Check(count > 0, "native window HEVC encoding");
            }
            Check(!MediaChildProcesses(ffmpegPath).Except(before).Any(), "native encoder cleanup");
        }
        finally
        {
            forms.Target.BeginInvoke(() => { forms.Cover.Close(); forms.Target.Close(); });
            Check(ui.Join(TimeSpan.FromSeconds(10)), "capture fixture closed");
        }
        if (uiError != null) throw uiError;
    }

    private static HashSet<int> MediaChildProcesses(string ffmpegPath)
    {
        var ids = new HashSet<int>();
        if (!OperatingSystem.IsWindows())
        {
            foreach (var process in Process.GetProcessesByName("ffmpeg")) { using (process) ids.Add(process.Id); }
            return ids;
        }
        // Only this runner's children belong to the test. Other sessions can decode concurrently.
        nint snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot == -1) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (bool found = Process32First(snapshot, ref entry); found; found = Process32Next(snapshot, ref entry))
                if (entry.ParentProcessId == Environment.ProcessId &&
                    string.Equals(entry.FileName, Path.GetFileName(ffmpegPath), StringComparison.OrdinalIgnoreCase))
                    ids.Add((int)entry.ProcessId);
        }
        finally { CloseHandle(snapshot); }
        return ids;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        internal uint Size, Usage, ProcessId;
        internal nuint DefaultHeapId;
        internal uint ModuleId, ThreadCount, ParentProcessId;
        internal int BasePriority;
        internal uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string FileName;
    }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "Process32FirstW")]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Process32First(nint snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "Process32NextW")]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Process32Next(nint snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(nint handle);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    private static void Check(bool value, string name) { if (!value) throw new InvalidOperationException("Video test failed: " + name); }
    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new InvalidOperationException("Video test expected " + typeof(T).Name);
    }
}
