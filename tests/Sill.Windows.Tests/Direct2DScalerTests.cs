using System.Runtime.InteropServices;
using Sill.Windows.Viewer;
using Sill.Windows.Video;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using AlphaMode = Vortice.DCommon.AlphaMode;

namespace Sill.Windows.Tests;

internal static class Direct2DScalerTests
{
    internal static void Run()
    {
        D3D11.D3D11CreateDevice(null, DriverType.Warp, DeviceCreationFlags.BgraSupport,
            [Vortice.Direct3D.FeatureLevel.Level_11_0], out var device, out _, out var draw).CheckError();
        using var graphics = device!;
        using var immediate = draw!;
        CheckMonitorCapture(graphics, immediate);
        using var dxgi = graphics.QueryInterface<IDXGIDevice>();
        using var d2d = D2D1.D2D1CreateDevice(dxgi, null);
        using var context = d2d.CreateDeviceContext(DeviceContextOptions.None);
        using var effect = new Vortice.Direct2D1.Effects.Scale(context);

        const int sourceSize = 4;
        const int outputSize = 16;
        byte[] checker = CreateChecker(sourceSize);
        using var input = CreateInput(context, checker, sourceSize, sourceSize, Format.B8G8R8A8_UNorm);
        using var bgraTargetTexture = CreateTarget(graphics, outputSize, outputSize, Format.B8G8R8A8_UNorm);
        using var bgraSurface = bgraTargetTexture.QueryInterface<IDXGISurface>();
        using var bgraTarget = context.CreateBitmapFromDxgiSurface(bgraSurface,
            BitmapProperties(Format.B8G8R8A8_UNorm, BitmapOptions.Target | BitmapOptions.CannotDraw));
        using var bgraReadback = CreateReadback(graphics, outputSize, outputSize, Format.B8G8R8A8_UNorm);

        byte[]? nearest = null;
        byte[]? linear = null;
        foreach (var mode in new[]
        {
            ScaleInterpolationMode.NearestNeighbor, ScaleInterpolationMode.Linear, ScaleInterpolationMode.Cubic,
            ScaleInterpolationMode.MultiSampleLinear, ScaleInterpolationMode.Anisotropic, ScaleInterpolationMode.HighQualityCubic
        })
        {
            Direct2DVideoScaler.Draw(context, effect, input, bgraTarget, mode,
                new System.Numerics.Vector2(4, 4), System.Numerics.Vector2.Zero);
            byte[] pixels = Readback(immediate, bgraTargetTexture, bgraReadback, outputSize, outputSize, 4);
            Check(pixels.Any(value => value != 0) && pixels.Distinct().Count() > 1,
                $"Direct2D {mode} draws the synthetic checker edge");
            if (mode == ScaleInterpolationMode.NearestNeighbor) nearest = pixels;
            if (mode == ScaleInterpolationMode.Linear) linear = pixels;
        }
        Check(nearest is not null && linear is not null && !nearest.SequenceEqual(linear),
            "Direct2D nearest-neighbor and linear scaling produce distinct checker pixels");

        const int hdrSize = 2;
        Half[] hdrValues =
        [
            (Half)2f, (Half)1.5f, (Half)4f, (Half)1f,
            (Half)2f, (Half)1.5f, (Half)4f, (Half)1f,
            (Half)2f, (Half)1.5f, (Half)4f, (Half)1f,
            (Half)2f, (Half)1.5f, (Half)4f, (Half)1f
        ];
        using var hdrInput = CreateInput(context, MemoryMarshal.AsBytes(hdrValues.AsSpan()).ToArray(), hdrSize, hdrSize,
            Format.R16G16B16A16_Float);
        using var hdrTargetTexture = CreateTarget(graphics, hdrSize, hdrSize, Format.R16G16B16A16_Float);
        using var hdrSurface = hdrTargetTexture.QueryInterface<IDXGISurface>();
        using var hdrTarget = context.CreateBitmapFromDxgiSurface(hdrSurface,
            BitmapProperties(Format.R16G16B16A16_Float, BitmapOptions.Target | BitmapOptions.CannotDraw));
        using var hdrReadback = CreateReadback(graphics, hdrSize, hdrSize, Format.R16G16B16A16_Float);
        Direct2DVideoScaler.Draw(context, effect, hdrInput, hdrTarget, ScaleInterpolationMode.Linear,
            System.Numerics.Vector2.One, System.Numerics.Vector2.Zero);
        byte[] hdrPixels = Readback(immediate, hdrTargetTexture, hdrReadback, hdrSize, hdrSize, 8);
        float red = (float)BitConverter.UInt16BitsToHalf(BitConverter.ToUInt16(hdrPixels, 0));
        float blue = (float)BitConverter.UInt16BitsToHalf(BitConverter.ToUInt16(hdrPixels, 4));
        Check(red > 1 && blue > 1, "Direct2D scaling preserves extended-range FP16 values above one");
    }

    private static byte[] CreateChecker(int size)
    {
        var pixels = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            byte value = ((x + y) & 1) == 0 ? (byte)255 : (byte)0;
            int offset = (y * size + x) * 4;
            pixels[offset] = value;
            pixels[offset + 1] = value;
            pixels[offset + 2] = value;
            pixels[offset + 3] = 255;
        }
        return pixels;
    }

    private static ID2D1Bitmap CreateInput(ID2D1DeviceContext context, byte[] pixels,
        int width, int height, Format format)
    {
        var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            return context.CreateBitmap(new SizeI(width, height), pinned.AddrOfPinnedObject(),
                (uint)(width * (format == Format.B8G8R8A8_UNorm ? 4 : 8)), BitmapProperties(format, BitmapOptions.None));
        }
        finally { pinned.Free(); }
    }

    private static void CheckMonitorCapture(ID3D11Device graphics, ID3D11DeviceContext draw)
    {
        var target = new CaptureTarget(CaptureTargetKind.VirtualMonitor, 1);
        var profile = new VideoProfile(128, 72);
        if (!VirtualMonitorCapture.CanDuplicate(target, profile) ||
            VirtualMonitorCapture.CanDuplicate(target with { NativeId = 0 }, profile) ||
            VirtualMonitorCapture.CanDuplicate(target with { Kind = CaptureTargetKind.Monitor }, profile) ||
            VirtualMonitorCapture.CanDuplicate(target, profile with { BitDepth = 10 }) ||
            VirtualMonitorCapture.CanDuplicate(target, profile with { DynamicRange = VideoDynamicRange.Hlg }))
            throw new InvalidOperationException("Only an SDR 8-bit virtual output may use desktop duplication.");

        // The WARP software adapter needs no desktop or physical GPU. Reuse the
        // converter across an exact copy and two resizes without a shader binding.
        using var reader = new HdrCaptureConverter(graphics, draw, 128, 72, hlg: false);
        byte[] pixels = new byte[128 * 72 * 4];
        var reference = new byte[pixels.Length];
        for (int i = 0; i < reference.Length; i += 4) { reference[i] = 2; reference[i + 3] = 255; }
        if (VirtualMonitorCapture.PictureChanged(pixels, reference))
            throw new InvalidOperationException("Idle desktop fell back due to alpha or rounding differences.");
        reference.AsSpan(0, 4096).Fill(125);
        if (!VirtualMonitorCapture.PictureChanged(pixels, reference))
            throw new InvalidOperationException("Stalled desktop with visible changes did not fall back.");
        foreach (int scale in new[] { 1, 2, 3, 1 })
        {
            using var texture = CreateTarget(graphics, 128 * scale, 72 * scale, Format.B8G8R8A8_UNorm);
            byte[] input = new byte[pixels.Length * scale * scale];
            for (int offset = 0; offset < input.Length; offset += 4)
            {
                input[offset] = (byte)(scale * 40);
                input[offset + 1] = 71;
                input[offset + 2] = 195;
                input[offset + 3] = 255;
            }
            draw.UpdateSubresource<byte>(input, texture, rowPitch: (uint)(128 * scale * 4));
            reader.Convert(texture, pixels);
            if (!pixels.AsSpan().SequenceEqual(input.AsSpan(0, pixels.Length)))
                throw new InvalidOperationException("The duplicated BGRA frame changed size, channels or intensity.");
        }
    }

    private static BitmapProperties1 BitmapProperties(Format format, BitmapOptions options) =>
        new(new Vortice.DCommon.PixelFormat(format, AlphaMode.Ignore), 96, 96, options);

    private static ID3D11Texture2D CreateTarget(ID3D11Device device, int width, int height, Format format) =>
        device.CreateTexture2D(new Texture2DDescription(format, (uint)width, (uint)height, 1, 1,
            BindFlags.RenderTarget, ResourceUsage.Default, CpuAccessFlags.None, 1, 0, ResourceOptionFlags.None));

    private static ID3D11Texture2D CreateReadback(ID3D11Device device, int width, int height, Format format) =>
        device.CreateTexture2D(new Texture2DDescription(format, (uint)width, (uint)height, 1, 1,
            BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read, 1, 0, ResourceOptionFlags.None));

    private static byte[] Readback(ID3D11DeviceContext context, ID3D11Texture2D source,
        ID3D11Texture2D staging, int width, int height, int bytesPerPixel)
    {
        context.CopyResource(staging, source);
        var mapped = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            int rowBytes = checked(width * bytesPerPixel);
            var pixels = new byte[checked(rowBytes * height)];
            for (int row = 0; row < height; row++)
                Marshal.Copy(mapped.DataPointer + row * (int)mapped.RowPitch, pixels, row * rowBytes, rowBytes);
            return pixels;
        }
        finally { context.Unmap(staging, 0); }
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException($"Failed: {description}");
    }
}
