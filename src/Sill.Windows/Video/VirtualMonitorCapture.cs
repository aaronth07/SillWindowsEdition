using System.Diagnostics;
using System.Runtime.InteropServices;
using Sill.Windows.Desktop;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Sill.Windows.Video;

// Some indirect display drivers expose an independent DXGI output, while others
// support only Windows Graphics Capture. Probe only the selected monitor.
internal static class VirtualMonitorCapture
{
    internal static bool CanDuplicate(CaptureTarget target, VideoProfile profile) =>
        target.Kind == CaptureTargetKind.VirtualMonitor && target.NativeId != 0 &&
        profile.DynamicRange == VideoDynamicRange.Sdr && profile.EffectiveBitDepth == 8;

    internal static async Task TryRunAsync(CaptureTarget target, VideoProfile profile)
    {
        if (!CanDuplicate(target, profile) || !DesktopSession.IsAvailable) return;
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint i = 0; factory.EnumAdapters1(i, out var adapter).Success; i++)
            {
                using (adapter)
                {
                    for (uint j = 0; adapter!.EnumOutputs(j, out var output).Success; j++)
                    {
                        using (output)
                        {
                            var description = output!.Description;
                            if (description.Monitor != target.NativeId) continue;
                            if (!description.AttachedToDesktop || description.Rotation != ModeRotation.Identity) return;
                            using var selected = output.QueryInterfaceOrNull<IDXGIOutput1>();
                            if (selected is null) return;
                            await DuplicateAsync(factory, adapter, selected, target, profile).ConfigureAwait(false);
                            return;
                        }
                    }
                }
            }
        }
        catch (Exception error) when (error is SharpGen.Runtime.SharpGenException or COMException or NotSupportedException or InvalidOperationException)
        {
            // Keep the same encoder pipe, dimensions and selected monitor on fallback.
        }
    }

    // Idle outputs produce no DXGI frames. Compare a sparse set of RGB samples
    // with the same monitor before abandoning a working static desktop.
    internal static bool PictureChanged(ReadOnlySpan<byte> frame, ReadOnlySpan<byte> reference)
    {
        if (frame.Length != reference.Length) return true;
        int changed = 0;
        for (int i = 0; i + 3 < frame.Length; i += 4 * 61)
        {
            if ((Math.Abs(frame[i] - reference[i]) > 24 || Math.Abs(frame[i + 1] - reference[i + 1]) > 24 ||
                Math.Abs(frame[i + 2] - reference[i + 2]) > 24) && ++changed >= 8) return true;
        }
        return false;
    }

    private static async Task DuplicateAsync(IDXGIFactory1 factory, IDXGIAdapter1 adapter, IDXGIOutput1 output,
        CaptureTarget target, VideoProfile profile)
    {
        D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
            [FeatureLevel.Level_11_0], out var device, out _, out var context).CheckError();
        using var graphics = device!;
        using var immediate = context!;
        using var duplication = output.DuplicateOutput(graphics);
        using var converter = new HdrCaptureConverter(graphics, immediate, profile.Width, profile.Height, hlg: false);
        var pixels = new byte[checked(profile.Width * profile.Height * 4)];
        using var sink = Console.OpenStandardOutput();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1d / profile.Fps));
        bool received = false;
        var sinceFrame = Stopwatch.StartNew();
        do
        {
            if (!factory.IsCurrent || !DesktopSession.IsAvailable) return;
            var result = duplication.AcquireNextFrame(received ? 0u : 250u, out _, out var desktop);
            if (result == Vortice.DXGI.ResultCode.WaitTimeout)
            {
                // A static desktop has no dirty rectangles. Repeat the last frame
                // for the fixed-rate encoder, but never publish an empty first frame.
                if (!received) return;
                if (GraphicsCaptureWorker.CaptureStalled(target.Kind, received, sinceFrame.Elapsed))
                {
                    using var probe = new GdiCaptureWorker.GdiCapture(target, profile);
                    probe.Capture();
                    if (PictureChanged(pixels, probe.Pixels)) return;
                    sinceFrame.Restart();
                }
            }
            else
            {
                result.CheckError();
                try
                {
                    using (desktop)
                    using (var texture = desktop!.QueryInterface<ID3D11Texture2D>())
                        converter.Convert(texture, pixels);
                    received = true;
                    sinceFrame.Restart();
                }
                finally { duplication.ReleaseFrame(); }
            }
            if (!factory.IsCurrent || !DesktopSession.IsAvailable) return;
            await sink.WriteAsync(pixels).ConfigureAwait(false);
        }
        while (await timer.WaitForNextTickAsync().ConfigureAwait(false));
    }
}
