using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Sill.Windows.Video;
using Sill.Windows.Viewer;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WinRT;

namespace Sill.Windows.UiTests;

public sealed partial class TestApplication
{
    internal static bool ResizeNativeVisualReview;

    // This optional review captures the process-owned viewer HWND through WGC.
    // Uncloaking it allows composition to draw controls omitted by RenderTargetBitmap.
    private static async Task CaptureResizeNativeReviewAsync(ViewerWindow viewer, string path, FrameworkElement? control = null, int inset = 0)
    {
        if (!GraphicsCaptureWorker.IsSupported)
            throw new InvalidOperationException("Native composition review requires Windows Graphics Capture. Use --resize-loopback-harness for the hidden resize checks.");
        nint handle = WinRT.Interop.WindowNative.GetWindowHandle(viewer);
        NativeHdrGetWindowThreadProcessId(handle, out uint owner);
        RequireResize(owner == (uint)Environment.ProcessId, "Native review can capture only the process-owned viewer.");
        nint foreground = NativeHdrGetForegroundWindow();
        nint previousStyle = NativeHdrGetWindowLongPtr(handle, -20);
        NativeHdrSetWindowLongPtr(handle, -20, previousStyle | 0x08000000); // WS_EX_NOACTIVATE
        try
        {
            int cloak = 0;
            Marshal.ThrowExceptionForHR(ViewerChromeNative.DwmSetWindowAttribute(handle, 13, ref cloak, sizeof(int)));
            ShowFrameWindow(handle, 4); // SW_SHOWNOACTIVATE
            await Task.Delay(350);
            System.Drawing.Rectangle? region = null;
            if (control is not null)
            {
                var root = (FrameworkElement)viewer.Content;
                var local = control.TransformToVisual(root).TransformBounds(new(0, 0, control.ActualWidth, control.ActualHeight));
                var origin = new NativeHdrPoint();
                RequireResize(NativeHdrClientToScreen(handle, ref origin), "Native viewer client bounds are unavailable.");
                Marshal.ThrowExceptionForHR(NativeHdrDwmGetWindowAttribute(handle, 9, out var bounds, Marshal.SizeOf<NativeHdrRect>()));
                double dpi = root.XamlRoot.RasterizationScale;
                region = new((int)Math.Ceiling(origin.X - bounds.Left + (local.X + inset) * dpi),
                    (int)Math.Ceiling(origin.Y - bounds.Top + (local.Y + inset) * dpi),
                    (int)Math.Floor((local.Width - inset * 2) * dpi), (int)Math.Floor((local.Height - inset * 2) * dpi));
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            await CaptureResizeWindowPixelsAsync(handle, owner, path, timeout.Token, region);
            RequireResize(NativeHdrGetForegroundWindow() == foreground, "Native composition review changed foreground focus.");
            Console.WriteLine($"PASS process-owned native WGC composition capture without activation: {Path.GetFileName(path)}.");
        }
        finally
        {
            int cloak = 1;
            _ = ViewerChromeNative.DwmSetWindowAttribute(handle, 13, ref cloak, sizeof(int));
            NativeHdrSetWindowLongPtr(handle, -20, previousStyle);
        }
    }

    private static async Task CaptureResizeWindowPixelsAsync(nint handle, uint owner, string path, CancellationToken token,
        System.Drawing.Rectangle? region)
        => await CaptureReviewFramesAsync(handle, owner, token, async capture =>
        {
            await Task.Delay(250, token);
            await capture(path, region);
        });

    private static async Task CaptureReviewFramesAsync(nint handle, uint owner, CancellationToken token,
        Func<Func<string, System.Drawing.Rectangle?, Task>, Task> review)
    {
        NativeHdrGetWindowThreadProcessId(handle, out uint actualOwner);
        RequireResize(actualOwner == owner && owner == Environment.ProcessId, "Only a fixture window can be captured.");
        var item = GraphicsCaptureWorker.CreateItem(new(CaptureTargetKind.Window, handle, owner));
        D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, [FeatureLevel.Level_11_0],
            out var device, out _, out var context).CheckError();
        using var graphics = device!;
        using var draw = context!;
        using var dxgi = graphics.QueryInterface<IDXGIDevice>();
        Marshal.ThrowExceptionForHR(NativeHdrCreateDevice(dxgi.NativePointer, out var abi));
        IDirect3DDevice captureDevice;
        try { captureDevice = MarshalInterface<IDirect3DDevice>.FromAbi(abi); }
        finally { Marshal.Release(abi); }
        using var ownedCaptureDevice = captureDevice;
        using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(captureDevice,
            DirectXPixelFormat.B8G8R8A8UIntNormalized, 3, item.Size);
        using var capture = pool.CreateCaptureSession(item);
        capture.IsCursorCaptureEnabled = false;
        var gate = new object();
        Direct3D11CaptureFrame? latest = null;
        bool stopped = false;
        void Arrived(Direct3D11CaptureFramePool sender, object args)
        {
            lock (gate)
            {
                if (stopped || sender.TryGetNextFrame() is not { } next) return;
                latest?.Dispose();
                latest = next;
            }
        }
        pool.FrameArrived += Arrived;
        try
        {
            capture.StartCapture();
            await review(CaptureAsync);
        }
        finally
        {
            pool.FrameArrived -= Arrived;
            lock (gate) { stopped = true; latest?.Dispose(); }
        }
        async Task CaptureAsync(string path, System.Drawing.Rectangle? region)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                Direct3D11CaptureFrame? next;
                lock (gate) { next = latest; latest = null; }
                if (next is null) { await Task.Delay(12, token); continue; }
                using var frame = next;
                using var texture = (ID3D11Texture2D)typeof(GraphicsCaptureWorker).GetMethod("GetTexture",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.Invoke(null, [frame.Surface])!;
                var description = texture.Description;
                description.Usage = ResourceUsage.Staging;
                description.BindFlags = BindFlags.None;
                description.CPUAccessFlags = CpuAccessFlags.Read;
                description.MiscFlags = ResourceOptionFlags.None;
                using var staging = graphics.CreateTexture2D(description);
                draw.CopyResource(staging, texture);
                var crop = region ?? new System.Drawing.Rectangle(0, 0, frame.ContentSize.Width, frame.ContentSize.Height);
                RequireResize(crop.Width > 0 && crop.Height > 0 && crop.Left >= 0 && crop.Top >= 0 &&
                    crop.Right <= description.Width && crop.Bottom <= description.Height &&
                    crop.Right <= frame.ContentSize.Width && crop.Bottom <= frame.ContentSize.Height,
                    "Native control capture lies outside the process-owned viewer.");
                int width = crop.Width, height = crop.Height;
                var pixels = new byte[checked(width * height * 4)];
                var mapped = draw.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                try
                {
                    for (int row = 0; row < height; row++)
                        Marshal.Copy(mapped.DataPointer + (row + crop.Y) * (int)mapped.RowPitch + crop.X * 4,
                            pixels, row * width * 4, width * 4);
                }
                finally { draw.Unmap(staging, 0); }
                // Small text crops can contain only a few antialiased colors. Inspect
                // actual RGB pixels and retry frames produced before composition is ready.
                if (!HasResizeCaptureColors(pixels, region is null ? 32 : 2))
                {
                    await Task.Delay(30, token);
                    continue;
                }
                using var file = File.Create(path);
                using var stream = file.AsRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    (uint)width, (uint)height, 96, 96, pixels);
                await encoder.FlushAsync();
                return;
            }
        }
    }

    private static bool HasResizeCaptureColors(byte[] pixels, int minimum)
    {
        var colors = new HashSet<int>();
        for (int offset = 0; offset < pixels.Length; offset += 4)
        {
            colors.Add(pixels[offset] | pixels[offset + 1] << 8 | pixels[offset + 2] << 16);
            if (colors.Count >= minimum) return true;
        }
        return false;
    }
}
