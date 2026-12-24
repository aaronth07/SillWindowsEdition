using System.Diagnostics;
using System.Runtime.InteropServices;
using Sill.Windows.Desktop;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace Sill.Windows.Video;

/// <summary>Captures the selected window or display without activating it.</summary>
internal static class GraphicsCaptureWorker
{
    internal static bool IsSupported
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            try { return GraphicsCaptureSession.IsSupported(); }
            catch (Exception error) when (error is COMException or InvalidOperationException or TypeLoadException) { return false; }
        }
    }

    internal static async Task RunAsync(CaptureTarget target, VideoProfile profile)
    {
        if (!IsSupported) throw new InvalidOperationException("Windows Graphics Capture is unavailable.");
        target.ValidateWindow();
        var item = CreateItem(target);
        var size = item.Size;
        if (size.Width is < 1 or > 8192 || size.Height is < 1 or > 8192 || (long)size.Width * size.Height > 33_554_432)
            throw new InvalidOperationException("Capture source dimensions exceed the supported limit.");
        D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
            [FeatureLevel.Level_11_0], out var device, out _, out var context).CheckError();
        using var ownedDevice = device!;
        using var ownedContext = context!;
        using var dxgi = ownedDevice.QueryInterface<IDXGIDevice>();
        Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out var abi));
        IDirect3DDevice captureDevice;
        try { captureDevice = MarshalInterface<IDirect3DDevice>.FromAbi(abi); }
        finally { Marshal.Release(abi); }
        using var ownedCaptureDevice = captureDevice;
        bool hdr = profile.DynamicRange == VideoDynamicRange.Hlg;
        bool highPrecision = profile.EffectiveBitDepth == 10;
        var pixelFormat = highPrecision ? DirectXPixelFormat.R16G16B16A16Float : DirectXPixelFormat.B8G8R8A8UIntNormalized;
        using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(captureDevice, pixelFormat, 2, size);
        using var session = pool.CreateCaptureSession(item);
        session.IsCursorCaptureEnabled = false;
        // Windows keeps its indicator when borderless capture is unavailable or denied.
        try { session.IsBorderRequired = false; }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException or NotSupportedException) { }
        using var converter = new HdrCaptureConverter(ownedDevice, ownedContext, profile.Width, profile.Height, hdr, highPrecision);
        var pixels = new byte[checked(profile.Width * profile.Height * (highPrecision ? 8 : 4))];
        bool received = false;
        bool closed = false;
        item.Closed += (_, _) => Volatile.Write(ref closed, true);
        session.StartCapture();
        using var output = Console.OpenStandardOutput();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1d / profile.Fps));
        var sinceFrame = Stopwatch.StartNew();
        do
        {
            if (!DesktopSession.IsAvailable || Volatile.Read(ref closed)) throw new InvalidOperationException("The capture source is unavailable.");
            target.ValidateWindow();
            var next = size;
            // The pool has two surfaces. When the compositor runs faster than the
            // encoder, converting the older one adds up to two capture intervals.
            using (var first = pool.TryGetNextFrame())
            using (var newer = first is null ? null : pool.TryGetNextFrame())
            {
                var frame = newer ?? first;
                if (frame == null)
                {
                    if (CaptureStalled(target.Kind, received, sinceFrame.Elapsed))
                        throw new TimeoutException("Windows Graphics Capture stopped delivering frames.");
                }
                else if (frame.ContentSize.Width != size.Width || frame.ContentSize.Height != size.Height)
                {
                    next = frame.ContentSize;
                    if (!CanResizePool(target.Kind, next.Width, next.Height))
                        throw new InvalidOperationException("The capture source size changed.");
                }
                else
                {
                    using var texture = GetTexture(frame.Surface);
                    converter.Convert(texture, pixels);
                    received = true;
                    sinceFrame.Restart();
                }
            }
            if (next.Width != size.Width || next.Height != size.Height)
            {
                // Recreate after returning the old surface. The converter keeps the
                // encoder dimensions stable until the resize ends.
                pool.Recreate(captureDevice, pixelFormat, 2, next);
                size = next;
                continue;
            }
            if (received) await output.WriteAsync(pixels);
        }
        while (await timer.WaitForNextTickAsync());
        GC.KeepAlive(item);
    }

    // An indirect monitor can deliver one frame during attachment and then stop updating.
    internal static bool CaptureStalled(CaptureTargetKind kind, bool received, TimeSpan elapsed) =>
        (!received || kind == CaptureTargetKind.VirtualMonitor) && elapsed >= TimeSpan.FromSeconds(3);

    internal static bool CanResizePool(CaptureTargetKind kind, int width, int height) =>
        kind == CaptureTargetKind.Window && width is >= 1 and <= 8192 && height is >= 1 and <= 8192 &&
        (long)width * height <= 33_554_432;

    internal static unsafe GraphicsCaptureItem CreateItem(CaptureTarget target)
    {
        const string name = "Windows.Graphics.Capture.GraphicsCaptureItem";
        Marshal.ThrowExceptionForHR(WindowsCreateString(name, (uint)name.Length, out var className));
        try
        {
            Guid interop = new("3628e81b-3cac-4c60-b7f4-23ce0e0c3356");
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(className, ref interop, out var factory));
            try
            {
                Guid iid = new("79c3f95b-31f7-4ec2-a464-632ef5d30760");
                var create = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)
                    (*(nint**)factory)[target.Kind == CaptureTargetKind.Window ? 3 : 4];
                nint item = 0;
                Marshal.ThrowExceptionForHR(create(factory, target.NativeId, &iid, &item));
                try { return MarshalInterface<GraphicsCaptureItem>.FromAbi(item); }
                finally { Marshal.Release(item); }
            }
            finally { Marshal.Release(factory); }
        }
        finally { _ = WindowsDeleteString(className); }
    }

    private static unsafe ID3D11Texture2D GetTexture(IDirect3DSurface surface)
    {
        Guid accessId = new("a9b3d012-3df2-4ee3-b8d1-8695f457d3c1");
        nint inspectable = ((IWinRTObject)surface).NativeObject.ThisPtr;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(inspectable, in accessId, out var access));
        try
        {
            Guid iid = typeof(ID3D11Texture2D).GUID;
            nint texture = 0;
            var get = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)access)[3];
            Marshal.ThrowExceptionForHR(get(access, &iid, &texture));
            return new ID3D11Texture2D(texture);
        }
        finally { Marshal.Release(access); GC.KeepAlive(surface); }
    }

    [DllImport("d3d11.dll", ExactSpelling = true)] private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint device, out nint result);
    [DllImport("combase.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] private static extern int WindowsCreateString(string source, uint length, out nint value);
    [DllImport("combase.dll", ExactSpelling = true)] private static extern int WindowsDeleteString(nint value);
    [DllImport("combase.dll", ExactSpelling = true)] private static extern int RoGetActivationFactory(nint name, ref Guid iid, out nint factory);
}
