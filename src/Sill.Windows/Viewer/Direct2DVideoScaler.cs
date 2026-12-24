using System.Numerics;
using Microsoft.UI.Xaml.Controls;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Windows.Storage.Streams;
using AlphaMode = Vortice.DCommon.AlphaMode;

namespace Sill.Windows.Viewer;

// Draw into a panel-sized swap chain so the compositor does not resample the chosen filter.
internal sealed class Direct2DVideoScaler(SwapChainPanel panel) : IDisposable
{
    internal bool SyncToRefresh { get; set; }
    internal SwapChainPresentation Presentation { get; } = new();
    private ID3D11Device? sdrDevice;
    private nint activeDevice, hdrTexture;
    private ID2D1DeviceContext? context;
    private ID2D1Effect? effect;
    private IDXGISwapChain3? chain;
    private ID2D1Bitmap1? input, target;
    private (int Width, int Height, Format Format) output;
    private Vector2 panelScale;
    private bool attached;

    internal bool PresentSdr(IBuffer pixels, int width, int height, int targetWidth, int targetHeight,
        float spanX, float spanY, bool leading, ScaleInterpolationMode filter)
    {
        if (sdrDevice is null)
        {
            D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                [Vortice.Direct3D.FeatureLevel.Level_11_0], out sdrDevice, out _, out var immediate).CheckError();
            immediate?.Dispose();
        }
        EnsureOutput(sdrDevice!, targetWidth, targetHeight, Format.B8G8R8A8_UNorm);
        if (input is null || hdrTexture != 0 || input.PixelSize.Width != width || input.PixelSize.Height != height)
        {
            effect!.SetInput(0, null, true);
            input?.Dispose();
            input = context!.CreateBitmap(new SizeI(width, height), 0, 0, Properties(Format.B8G8R8A8_UNorm, BitmapOptions.None));
            hdrTexture = 0;
        }
        Upload(input!, pixels, width, height);
        return Present(width, height, spanX, spanY, leading, filter);
    }

    internal bool PresentHdr(ID3D11Device device, ID3D11Texture2D texture, int width, int height, int targetWidth,
        int targetHeight, float spanX, float spanY, bool leading, ScaleInterpolationMode filter)
    {
        EnsureOutput(device, targetWidth, targetHeight, Format.R16G16B16A16_Float);
        if (input is null || hdrTexture != texture.NativePointer)
        {
            effect!.SetInput(0, null, true);
            input?.Dispose();
            using var surface = texture.QueryInterface<IDXGISurface>();
            input = context!.CreateBitmapFromDxgiSurface(surface, Properties(Format.R16G16B16A16_Float, BitmapOptions.None));
            hdrTexture = texture.NativePointer;
        }
        return Present(width, height, spanX, spanY, leading, filter);
    }

    private static BitmapProperties1 Properties(Format format, BitmapOptions options) =>
        new(new Vortice.DCommon.PixelFormat(format, AlphaMode.Ignore), 96, 96, options);

    private static void Upload(ID2D1Bitmap bitmap, IBuffer pixels, int width, int height)
    {
        using var buffer = new BitmapBuffer(pixels, checked(width * height * 4));
        bitmap.CopyFromMemory(buffer.Address, (uint)width * 4).CheckError();
    }

    private void EnsureOutput(ID3D11Device device, int width, int height, Format format)
    {
        if (activeDevice != device.NativePointer)
        {
            ReleaseResources();
            using var dxgi = device.QueryInterface<IDXGIDevice>();
            using var d2d = D2D1.D2D1CreateDevice(dxgi, null);
            context = d2d.CreateDeviceContext(DeviceContextOptions.None);
            effect = new Vortice.Direct2D1.Effects.Scale(context);
            activeDevice = device.NativePointer;
        }
        if (target is not null && output == (width, height, format)) return;
        Presentation.Clear();
        if (chain is not null && output.Format == format)
        {
            context!.Target = null;
            target?.Dispose(); target = null;
            chain.ResizeBuffers(2, (uint)width, (uint)height, format, SwapChainFlags.None).CheckError();
        }
        else
        {
            ReleaseOutput();
            using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
            using var adapter = dxgiDevice.GetAdapter();
            using var factory = adapter.GetParent<IDXGIFactory2>();
            using var composition = factory.CreateSwapChainForComposition(device, new SwapChainDescription1
            {
                Width = (uint)width, Height = (uint)height, Format = format, SampleDescription = new(1, 0),
                BufferUsage = Usage.RenderTargetOutput, BufferCount = 2, SwapEffect = SwapEffect.FlipSequential,
                Scaling = Scaling.Stretch, AlphaMode = Vortice.DXGI.AlphaMode.Ignore
            });
            chain = composition.QueryInterface<IDXGISwapChain3>();
            if (format == Format.R16G16B16A16_Float)
                chain.SetColorSpace1(ColorSpaceType.RgbFullG10NoneP709);
        }
        using var surface = chain.GetBuffer<IDXGISurface>(0);
        target = context!.CreateBitmapFromDxgiSurface(surface, Properties(format, BitmapOptions.Target | BitmapOptions.CannotDraw));
        output = (width, height, format);
    }

    private bool Present(int width, int height, float spanX, float spanY, bool leading, ScaleInterpolationMode filter)
    {
        Presentation.Clear();
        var scale = new Vector2(output.Width / (width * spanX), output.Height / (height * spanY));
        var offset = leading ? Vector2.Zero : new Vector2((output.Width - width * scale.X) / 2, (output.Height - height * scale.Y) / 2);
        Draw(context!, effect!, input!, target!, filter, scale, offset);
        var transform = new Vector2((float)panel.Width / output.Width, (float)panel.Height / output.Height);
        if (transform != panelScale)
        {
            chain!.MatrixTransform = Matrix3x2.CreateScale(transform);
            panelScale = transform;
        }
        if (!attached)
        {
            HdrViewerSurface.Attach(panel, chain!.NativePointer);
            attached = true;
        }
        return Presentation.Present(chain!, SyncToRefresh);
    }

    internal bool RetryPresent() => chain is not null && Presentation.Retry(chain, SyncToRefresh);

    internal static void Draw(ID2D1DeviceContext context, ID2D1Effect effect, ID2D1Bitmap input,
        ID2D1Bitmap target, ScaleInterpolationMode filter, Vector2 scale, Vector2 offset)
    {
        effect.SetInput(0, input, true);
        effect.SetValue((uint)ScaleProperties.Scale, scale);
        effect.SetValue((uint)ScaleProperties.InterpolationMode, filter);
        effect.SetValue((uint)ScaleProperties.BorderMode, BorderMode.Hard);
        context.Target = target;
        context.BeginDraw();
        try
        {
            using var image = effect.Output;
            context.DrawImage(image, offset, null, Vortice.Direct2D1.InterpolationMode.NearestNeighbor, CompositeMode.SourceCopy);
        }
        finally { context.EndDraw().CheckError(); }
    }

    private void ReleaseOutput()
    {
        Presentation.Clear();
        try { if (attached) HdrViewerSurface.Attach(panel, 0); }
        finally
        {
            attached = false;
            panelScale = default;
            if (context is not null) context.Target = null;
            target?.Dispose(); target = null;
            chain?.Dispose(); chain = null;
        }
    }

    private void ReleaseResources()
    {
        try { ReleaseOutput(); }
        finally
        {
            effect?.Dispose(); effect = null;
            input?.Dispose(); input = null;
            context?.Dispose(); context = null;
            activeDevice = hdrTexture = 0;
        }
    }

    public void Dispose()
    {
        try { ReleaseResources(); }
        finally { sdrDevice?.Dispose(); sdrDevice = null; }
    }
}
