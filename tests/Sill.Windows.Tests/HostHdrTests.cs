using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Sill.Windows.Protocol;
using Sill.Windows.Video;
using Sill.Windows.Viewer;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class HostHdrTests
{
    internal static void Run()
    {
        Check(Wire.Decode<DeviceHello>("{\"protocol\":1,\"videoHDR\":\"hevc-main10-hlg\"}"u8.ToArray())!.SupportsHlg,
            "host accepts exact HDR capability");
        foreach (string json in new[] { "{\"protocol\":1}", "{\"videoHDR\":\"HEVC-MAIN10-HLG\"}", "{\"videoHDR\":\"unknown\"}" })
            Check(!Wire.Decode<DeviceHello>(System.Text.Encoding.UTF8.GetBytes(json))!.SupportsHlg, "host preserves SDR for absent and unknown capabilities");
        new VideoProfile(DynamicRange: VideoDynamicRange.Hlg).Validate();
        D3D11.D3D11CreateDevice(null, DriverType.Warp, DeviceCreationFlags.BgraSupport, [FeatureLevel.Level_11_0],
            out var device, out _, out var context).CheckError();
        using var graphics = device!;
        using var draw = context!;
        using var texture = graphics.CreateTexture2D(new(Format.R16G16B16A16_Float, 6, 2, 1, 1, BindFlags.ShaderResource));
        Half[] levels = [(Half)0, (Half).25f, (Half)1, (Half)(203f / 80), (Half)12.5f, (Half)25];
        var pixels = new Half[6 * 2 * 4];
        for (int y = 0; y < 2; y++)
            for (int x = 0; x < 6; x++)
            {
                int offset = (y * 6 + x) * 4;
                pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = levels[x]; pixels[offset + 3] = (Half)1;
            }
        draw.UpdateSubresource<Half>(pixels, texture, rowPitch: 6 * 8);
        using var converter = new HdrCaptureConverter(graphics, draw, 6, 2);
        byte[] result = new byte[6 * 2 * 8];
        converter.Convert(texture, result);
        for (int x = 0; x < 6; x++)
        {
            double display = (double)levels[x] * .08;
            double scene = Math.Pow(display, 1 / 1.2);
            double signal = scene <= 1d / 12 ? Math.Sqrt(3 * scene) : .17883277 * Math.Log(12 * scene - .28466892) + .55991073;
            double expected = Math.Clamp(signal, 0, 1);
            for (int component = 0; component < 3; component++)
            {
                double actual = BinaryPrimitives.ReadUInt16LittleEndian(result.AsSpan(x * 8 + component * 2)) / 65535d;
                Check(Math.Abs(actual - expected) < .001, "scRGB gradient uses BT.2100 inverse OOTF and HLG transfer");
            }
        }
        // Saturated Rec.709 red must gain green and blue components in the larger BT.2020 gamut.
        Array.Clear(pixels);
        for (int i = 0; i < pixels.Length; i += 4) { pixels[i] = (Half)1; pixels[i + 3] = (Half)1; }
        draw.UpdateSubresource<Half>(pixels, texture, rowPitch: 6 * 8);
        converter.Convert(texture, result);
        ushort red = BinaryPrimitives.ReadUInt16LittleEndian(result), green = BinaryPrimitives.ReadUInt16LittleEndian(result.AsSpan(2)),
            blue = BinaryPrimitives.ReadUInt16LittleEndian(result.AsSpan(4));
        Check(red > green && green > blue && blue > 0, "capture converts Rec.709 primaries to Rec.2020");

        // SDR10 begins with floating-point capture and keeps sub-eight-bit changes before encoding.
        for (int y = 0; y < 2; y++)
            for (int x = 0; x < 6; x++)
            {
                int offset = (y * 6 + x) * 4;
                pixels[offset] = pixels[offset + 1] = pixels[offset + 2] = (Half)(.24f + x * .0005f);
                pixels[offset + 3] = (Half)1;
            }
        draw.UpdateSubresource<Half>(pixels, texture, rowPitch: 6 * 8);
        using var sdr10 = new HdrCaptureConverter(graphics, draw, 6, 2, hlg: false, highPrecision: true);
        sdr10.Convert(texture, result);
        var precise = new HashSet<ushort>();
        for (int x = 0; x < 6; x++)
        {
            ushort code = BinaryPrimitives.ReadUInt16LittleEndian(result.AsSpan(x * 8));
            precise.Add(code);
            double expected = 1.099 * Math.Pow((double)pixels[x * 4], .45) - .099;
            Check(Math.Abs(code / 65535d - expected) < .0001, "SDR10 capture applies BT.709 transfer to linear Rec.709");
        }
        Check(precise.Count == 6 && precise.Select(code => code >> 8).Distinct().Count() < 6,
            "floating-point SDR capture retains distinguishable values below eight-bit precision");
    }

    internal static async Task RunFfmpegAsync(string ffmpeg, CaptureTarget? native = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        int count = 0;
        int keys = 0;
        var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decoded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var receiver = new ViewerVideoSession(ffmpeg, frame =>
        {
            try
            {
                using (frame) Check(frame.Hlg is { Width: 128, Height: 72 } && frame.Data.Length >= 128 * 72 * 3,
                    "host Main 10 HLG decodes as P010");
                decoded.TrySetResult();
            }
            catch (Exception error) { decoded.TrySetException(error); }
        }, () => { }, true, timeout.Token, hardwareAcceleration: false);
        await using var source = new FfmpegVideoSource(ffmpeg, native ?? new(CaptureTargetKind.Synthetic),
            new(128, 72, 15, 500_000, VideoDynamicRange.Hlg));
        var streaming = source.RunAsync(async (frame, token) =>
        {
            if (frame.ParameterSets != null)
            {
                Check(HevcConfiguration.Parse(frame.ParameterSets) is { Hlg: { Width: 128, Height: 72 }, UnsupportedHdr: false },
                    "host emits Main 10 HLG BT.2020 video-range metadata");
                Check(await receiver.ConfigureAsync(frame.ParameterSets), "receiver accepts host HDR configuration");
            }
            Check(await receiver.WriteAsync(frame.Payload, frame.IsKeyframe, token) == true, "receiver accepts host HDR frame");
            count++;
            if (frame.IsKeyframe) keys++;
            if (count == 3) source.RequestKeyframe();
            if (keys >= 2 && count >= 5) restarted.TrySetResult();
        }, timeout.Token);
        try
        {
            var expected = Task.WhenAll(decoded.Task, restarted.Task);
            await Task.WhenAny(expected, streaming).WaitAsync(timeout.Token);
            if (!expected.IsCompleted) await streaming;
            await expected.WaitAsync(timeout.Token);
            Check(count > 0, "HDR encoder emitted frames");
        }
        finally
        {
            await timeout.CancelAsync();
            try { await streaming; }
            catch (Exception error) when (timeout.IsCancellationRequested && error is OperationCanceledException or IOException) { }
        }
    }

    internal static async Task RunNativeAsync(string ffmpeg)
    {
        if (!GraphicsCaptureWorker.IsSupported)
        {
            Console.WriteLine("SKIP HDR window capture: Windows Graphics Capture is unavailable. SDR capture remains available.");
            return;
        }
        var ready = new TaskCompletionSource<System.Windows.Forms.Form>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ui = new Thread(() =>
        {
            try
            {
                using var window = new CaptureFixture { Text = "Sill HDR capture fixture", BackColor = System.Drawing.Color.Red,
                    ShowInTaskbar = false, FormBorderStyle = System.Windows.Forms.FormBorderStyle.None,
                    StartPosition = System.Windows.Forms.FormStartPosition.Manual, Bounds = new(40, 40, 320, 180) };
                window.Shown += (_, _) => ready.TrySetResult(window);
                System.Windows.Forms.Application.Run(window);
            }
            catch (Exception error) { ready.TrySetException(error); }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        var fixture = await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            var target = new CaptureTarget(CaptureTargetKind.Window, fixture.Handle, (uint)Environment.ProcessId);
            using var process = new Process { StartInfo = GdiCaptureWorker.CreateStartInfo(target,
                new(128, 72, 15, 500_000, VideoDynamicRange.Hlg)) };
            process.Start();
            var errors = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var stop = timeout.Token.Register(() => { try { process.Kill(true); } catch (InvalidOperationException) { } });
            try
            {
                byte[] pixels = new byte[128 * 72 * 8];
                await process.StandardOutput.BaseStream.ReadExactlyAsync(pixels, timeout.Token);
                int middle = (36 * 128 + 64) * 8;
                ushort red = BinaryPrimitives.ReadUInt16LittleEndian(pixels.AsSpan(middle));
                ushort green = BinaryPrimitives.ReadUInt16LittleEndian(pixels.AsSpan(middle + 2));
                Check(red > green && red > 1000, "native floating-point capture contains the generated red window");
            }
            finally
            {
                if (!process.HasExited) process.Kill(true);
                await process.WaitForExitAsync();
                string diagnostic = await errors;
                if (!string.IsNullOrWhiteSpace(diagnostic)) Console.WriteLine(diagnostic);
            }
            foreach (bool direct in new[] { false, true })
            {
                var start = GdiCaptureWorker.CreateStartInfo(target, new(128, 72, 15, 500_000));
                if (direct)
                {
                    int index = start.ArgumentList.IndexOf("--internal-capture-worker");
                    if (index < 0) throw new InvalidOperationException("Capture worker argument is missing.");
                    while (start.ArgumentList.Count > index) start.ArgumentList.RemoveAt(index);
                    start.ArgumentList.Add("--test-sdr-graphics-capture");
                    start.ArgumentList.Add(((long)target.NativeId).ToString(System.Globalization.CultureInfo.InvariantCulture));
                    start.ArgumentList.Add(target.ExpectedProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                using var sdr = new Process { StartInfo = start };
                sdr.Start();
                var diagnostic = sdr.StandardError.ReadToEndAsync();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var stopSdr = deadline.Token.Register(() => { try { sdr.Kill(true); } catch (InvalidOperationException) { } });
                try
                {
                    byte[] pixels = new byte[128 * 72 * 4];
                    await sdr.StandardOutput.BaseStream.ReadExactlyAsync(pixels, deadline.Token);
                    int middle = (36 * 128 + 64) * 4;
                    Check(pixels[middle + 2] > 200 && pixels[middle] < 40 && pixels[middle + 1] < 40,
                        direct ? "Windows Graphics Capture SDR BGRA contains the generated red window" :
                            "native SDR BGRA capture contains the generated red window");
                }
                finally
                {
                    if (!sdr.HasExited) sdr.Kill(true);
                    await sdr.WaitForExitAsync();
                    string error = await diagnostic;
                    if (!string.IsNullOrWhiteSpace(error)) Console.WriteLine(error);
                }
            }
            using (var rejected = new Process { StartInfo = GdiCaptureWorker.CreateStartInfo(target with { ExpectedProcessId = uint.MaxValue },
                new(128, 72, 15, 500_000, VideoDynamicRange.Hlg)) })
            {
                rejected.Start();
                var diagnostic = rejected.StandardError.ReadToEndAsync();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var stopRejected = deadline.Token.Register(() => { try { rejected.Kill(true); } catch (InvalidOperationException) { } });
                byte[] first = new byte[1];
                int read = await rejected.StandardOutput.BaseStream.ReadAsync(first, deadline.Token);
                await rejected.WaitForExitAsync(deadline.Token);
                Check(read == 0 && rejected.ExitCode != 0 && (await diagnostic).Contains("owner", StringComparison.Ordinal),
                    "HDR worker rejects a reused window handle before capturing");
            }
            await RunFfmpegAsync(ffmpeg, target);
            Console.WriteLine("PASS nonactivating generated-window HDR capture, Main 10 metadata, encode and P010 decode");
        }
        finally
        {
            fixture.BeginInvoke(() => fixture.Close());
            Check(ui.Join(TimeSpan.FromSeconds(10)), "HDR fixture closes");
        }
    }

    private sealed class CaptureFixture : System.Windows.Forms.Form
    {
        protected override bool ShowWithoutActivation => true;
    }
}
