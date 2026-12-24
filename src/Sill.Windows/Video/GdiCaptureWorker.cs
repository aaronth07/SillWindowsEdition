using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using Sill.Windows.Desktop;

namespace Sill.Windows.Video;

/// <summary>Runs synchronous Windows capture in a child process that the stream owner can terminate.</summary>
public static class GdiCaptureWorker
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (!OperatingSystem.IsWindows() || args.Length is not (6 or 7 or 8)) return 2;
        try
        {
            // Capture bounds and pixels must use physical coordinates on mixed-DPI desktops.
            SetProcessDpiAwarenessContext(-4);
            if (!Enum.TryParse<CaptureTargetKind>(args[0], out var kind) || !Enum.IsDefined(kind) || kind == CaptureTargetKind.Synthetic ||
                !long.TryParse(args[1], CultureInfo.InvariantCulture, out var id) ||
                !uint.TryParse(args[2], CultureInfo.InvariantCulture, out var pid) ||
                !int.TryParse(args[3], out var width) || !int.TryParse(args[4], out var height) || !int.TryParse(args[5], out var fps)) return 2;
            var range = VideoDynamicRange.Sdr;
            if (args.Length >= 7 && (!Enum.TryParse(args[6], out range) || !Enum.IsDefined(range))) return 2;
            int depth = 8;
            if (args.Length == 8 && !int.TryParse(args[7], out depth)) return 2;
            var profile = new VideoProfile(width, height, fps, DynamicRange: range, BitDepth: depth);
            profile.Validate();
            if (profile.EffectiveBitDepth == 10)
            {
                await GraphicsCaptureWorker.RunAsync(new(kind, (nint)id, pid), profile);
                return 0;
            }
            if (kind == CaptureTargetKind.VirtualMonitor)
                await VirtualMonitorCapture.TryRunAsync(new(kind, (nint)id, pid), profile);
            if (!DesktopSession.IsAvailable) return 1;
            if (GraphicsCaptureWorker.IsSupported)
            {
                try
                {
                    await GraphicsCaptureWorker.RunAsync(new(kind, (nint)id, pid), profile);
                    return 0;
                }
                catch (Exception error) when (error is COMException or InvalidOperationException or SharpGen.Runtime.SharpGenException or TypeLoadException or TimeoutException)
                {
                    // Preserve the raw BGRA stream when desktop composition cannot capture this target.
                }
            }
            using var capture = new GdiCapture(new CaptureTarget(kind, (nint)id, pid), profile);
            using var output = Console.OpenStandardOutput();
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1d / fps));
            do { capture.Capture(); await output.WriteAsync(capture.Pixels); }
            while (await timer.WaitForNextTickAsync());
            return 0;
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync($"Capture stopped: {ex.Message}");
            return 1;
        }
    }

    internal static ProcessStartInfo CreateStartInfo(CaptureTarget target, VideoProfile profile)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Capture executable could not be located.");
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            string entry = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name
                ?? throw new InvalidOperationException("Capture requires an executable entry assembly.");
            info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, entry + ".dll"));
        }
        foreach (var argument in new[] { "--internal-capture-worker", target.Kind.ToString(), ((long)target.NativeId).ToString(CultureInfo.InvariantCulture), target.ExpectedProcessId.ToString(CultureInfo.InvariantCulture), profile.Width.ToString(CultureInfo.InvariantCulture), profile.Height.ToString(CultureInfo.InvariantCulture), profile.Fps.ToString(CultureInfo.InvariantCulture) }) info.ArgumentList.Add(argument);
        if (profile.DynamicRange == VideoDynamicRange.Hlg || profile.EffectiveBitDepth == 10) info.ArgumentList.Add(profile.DynamicRange.ToString());
        if (profile.EffectiveBitDepth == 10) info.ArgumentList.Add(profile.EffectiveBitDepth.ToString(CultureInfo.InvariantCulture));
        return info;
    }

    internal sealed class GdiCapture : IDisposable
    {
        private readonly CaptureTarget target;
        private readonly VideoProfile profile;
        private readonly Rect bounds;
        private nint sourceDc, outputDc, sourceBitmap, outputBitmap, sourceOld, outputOld, outputPixels;
        public byte[] Pixels { get; }

        public GdiCapture(CaptureTarget target, VideoProfile profile)
        {
            this.target = target;
            this.profile = profile;
            bounds = GetBounds();
            var width = bounds.Right - bounds.Left;
            var height = bounds.Bottom - bounds.Top;
            if (width is < 1 or > 8192 || height is < 1 or > 8192 || (long)width * height > 33_554_432) throw new InvalidOperationException("Capture source dimensions exceed the supported limit.");
            Pixels = new byte[checked(profile.Width * profile.Height * 4)];
            try
            {
                sourceDc = CreateCompatibleDC(0); outputDc = CreateCompatibleDC(0);
                sourceBitmap = MakeBitmap(width, height, out _);
                outputBitmap = MakeBitmap(profile.Width, profile.Height, out outputPixels);
                if (sourceDc == 0 || outputDc == 0 || sourceBitmap == 0 || outputBitmap == 0) throw new InvalidOperationException("Windows could not allocate capture surfaces.");
                sourceOld = SelectObject(sourceDc, sourceBitmap); outputOld = SelectObject(outputDc, outputBitmap);
                if (sourceOld == 0 || outputOld == 0 || sourceOld == -1 || outputOld == -1) throw new InvalidOperationException("Windows could not select capture surfaces.");
                SetStretchBltMode(outputDc, 4);
            }
            catch { Dispose(); throw; }
        }

        private Rect GetBounds()
        {
            if (target.Kind == CaptureTargetKind.Window)
            {
                target.ValidateWindow();
                if (!GetWindowRect(target.NativeId, out var rect)) throw new InvalidOperationException("The selected window bounds are unavailable.");
                return rect;
            }
            var monitor = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (target.NativeId == 0 || !GetMonitorInfoW(target.NativeId, ref monitor)) throw new InvalidOperationException("The selected monitor is unavailable.");
            return monitor.Monitor;
        }

        public void Capture()
        {
            if (!DesktopSession.IsAvailable)
                throw new InvalidOperationException("The interactive desktop is unavailable.");
            var currentBounds = GetBounds();
            if (currentBounds.Right - currentBounds.Left != bounds.Right - bounds.Left ||
                currentBounds.Bottom - currentBounds.Top != bounds.Bottom - bounds.Top ||
                (target.Kind != CaptureTargetKind.Window && currentBounds != bounds))
                throw new InvalidOperationException("Capture source dimensions changed; select the source again.");
            var width = bounds.Right - bounds.Left;
            var height = bounds.Bottom - bounds.Top;
            if (!PatBlt(sourceDc, 0, 0, width, height, 0x00000042)) throw new InvalidOperationException("Capture surface clearing failed.");
            if (target.Kind == CaptureTargetKind.Window)
            {
                if (!PrintWindow(target.NativeId, sourceDc, 2)) throw new InvalidOperationException("The selected application could not provide its window image.");
            }
            else
            {
                var desktop = GetDC(0);
                try
                {
                    if (desktop == 0 || !BitBlt(sourceDc, 0, 0, width, height, desktop, bounds.Left, bounds.Top, 0x40CC0020)) throw new InvalidOperationException("Monitor capture failed.");
                }
                finally { if (desktop != 0) ReleaseDC(0, desktop); }
            }
            var source = new Rectangle(0, 0, width, height);
            int scaledWidth, scaledHeight;
            if (target.Kind == CaptureTargetKind.Window)
            {
                var outer = new Rectangle(currentBounds.Left, currentBounds.Top, width, height);
                var visible = WindowCaptureBounds.GetVisibleBounds(target.NativeId, outer);
                source = new Rectangle(visible.Left - outer.Left, visible.Top - outer.Top, visible.Width, visible.Height);
                scaledWidth = profile.Width;
                scaledHeight = profile.Height;
            }
            else
            {
                var scale = Math.Min((double)profile.Width / width, (double)profile.Height / height);
                scaledWidth = Math.Max(1, (int)(width * scale));
                scaledHeight = Math.Max(1, (int)(height * scale));
            }
            if (!PatBlt(outputDc, 0, 0, profile.Width, profile.Height, 0x00000042) ||
                !StretchBlt(outputDc, (profile.Width - scaledWidth) / 2, (profile.Height - scaledHeight) / 2, scaledWidth, scaledHeight, sourceDc, source.X, source.Y, source.Width, source.Height, 0x00CC0020)) throw new InvalidOperationException("Capture scaling failed.");
            GdiFlush();
            if (!DesktopSession.IsAvailable)
                throw new InvalidOperationException("The interactive desktop changed during capture.");
            // PrintWindow can block while the selected app hides or exits.
            if (target.Kind == CaptureTargetKind.Window) target.ValidateWindow();
            else if (GetBounds() != bounds) throw new InvalidOperationException("The selected display changed during capture.");
            Marshal.Copy(outputPixels, Pixels, 0, Pixels.Length);
        }

        public void Dispose()
        {
            if (sourceOld != 0 && sourceOld != -1) SelectObject(sourceDc, sourceOld);
            if (outputOld != 0 && outputOld != -1) SelectObject(outputDc, outputOld);
            if (sourceBitmap != 0) DeleteObject(sourceBitmap);
            if (outputBitmap != 0) DeleteObject(outputBitmap);
            if (sourceDc != 0) DeleteDC(sourceDc);
            if (outputDc != 0) DeleteDC(outputDc);
            sourceBitmap = outputBitmap = sourceDc = outputDc = 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)] private record struct Rect(int Left, int Top, int Right, int Bottom);
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfo { public uint Size; public int Width, Height; public ushort Planes, BitCount; public uint Compression, ImageSize; public int XPels, YPels; public uint Colors, ImportantColors; }
    private static nint MakeBitmap(int width, int height, out nint pixels) { var info = new BitmapInfo { Size = 40, Width = width, Height = -height, Planes = 1, BitCount = 32 }; return CreateDIBSection(0, ref info, 0, out pixels, 0, 0); }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetProcessDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(nint window, out Rect bounds);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PrintWindow(nint window, nint dc, uint flags);
    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint usage, out nint pixels, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint bitmap);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GdiFlush();
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(nint dc, int mode);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PatBlt(nint dc, int x, int y, int width, int height, uint operation);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool BitBlt(nint dst, int x, int y, int width, int height, nint src, int sx, int sy, uint operation);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool StretchBlt(nint dst, int x, int y, int width, int height, nint src, int sx, int sy, int sw, int sh, uint operation);
}
