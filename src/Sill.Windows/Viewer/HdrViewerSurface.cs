using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Controls;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using WinRT;
using static Vortice.Direct3D11.D3D11;
using static Vortice.DXGI.DXGI;

namespace Sill.Windows.Viewer;

internal sealed class HdrViewerSurface(SwapChainPanel panel) : IDisposable
{
    internal bool SyncToRefresh { get; set; }
    internal SwapChainPresentation Presentation { get; } = new();
    private const ColorSpaceType ScRgb = ColorSpaceType.RgbFullG10NoneP709;
    private static readonly Guid SwapChainPanelNative = new("63aad0b8-7c24-40ff-85a8-640d944cc325");
    private ID3D11Device? device;
    private ID3D11DeviceContext? context;
    private IDXGISwapChain3? swapChain;
    private ID3D11Texture2D? luma, chroma;
    private ID3D11ShaderResourceView? lumaView, chromaView;
    private ID3D11RenderTargetView? renderTarget;
    private ID3D11VertexShader? vertexShader;
    private ID3D11PixelShader? pixelShader;
    private ID3D11SamplerState? sampler;
    private ID3D11Buffer? constants;
    private enum SurfaceEncoding { Hlg, Rgb16, Sdr10 }
    private (int Width, int Height, int ChromaLocation)? activeFormat;
    private SurfaceEncoding activeEncoding;
    private nint deviceMonitor;
    private bool attached;
    private Vector2 outputScale;
    internal Func<ID3D11Device, ID3D11Texture2D, bool?>? DrawScaled { get; set; }

    internal bool Prepare(nint window, bool requireHdr = true)
    {
        if (requireHdr && !IsHdrEnabled(window)) return false;
        try
        {
            EnsureDevice(window);
            Configure(new(16, 16, 0));
            Attach(panel, swapChain!.NativePointer);
            attached = true;
            Clear();
            return true;
        }
        catch (Exception exception) when (IsGraphicsError(exception))
        {
            Dispose();
            return false;
        }
    }

    internal static bool IsGraphicsError(Exception exception) =>
        exception is SharpGen.Runtime.SharpGenException or COMException or InvalidCastException or DllNotFoundException
            or EntryPointNotFoundException or InvalidOperationException;

    internal static bool IsHdrEnabled(nint window) => GetDisplayInfo(window).Enabled;

    internal static HdrDisplayInfo GetDisplayInfo(nint window) => GetMonitorInfo(MonitorFromWindow(window, 2));

    internal static HdrDisplayInfo GetMonitorInfo(nint monitor)
    {
        try
        {
            using var factory = CreateDXGIFactory1<IDXGIFactory1>();
            for (uint index = 0; factory.EnumAdapters1(index, out var adapter).Success; index++)
            {
                using (adapter)
                {
                    for (uint outputIndex = 0; adapter!.EnumOutputs(outputIndex, out var output).Success; outputIndex++)
                    {
                        using (output)
                        {
                            if (output!.Description.Monitor != monitor) continue;
                            using var advanced = output.QueryInterfaceOrNull<IDXGIOutput6>();
                            if (advanced is null) return new(false, 1000);
                            var description = advanced.Description1;
                            return new(description.ColorSpace == ColorSpaceType.RgbFullG2084NoneP2020,
                                HdrDisplayInfo.ValidPeak(description.MaxLuminance));
                        }
                    }
                }
            }
        }
        catch (Exception exception) when (IsGraphicsError(exception)) { }
        return new(false, 1000);
    }

    internal bool Present(ViewerVideoFrame frame, bool hdrDisplay, float horizontalSpan = 1, float verticalSpan = 1,
        float peakNits = 1000, bool alignLeading = false)
    {
        if (device is null) throw new InvalidOperationException("The scRGB presentation device is unavailable.");
        ((int Width, int Height, int ChromaLocation) format, SurfaceEncoding encoding) = frame switch
        {
            { Hlg: { } hlg } => ((hlg.Width, hlg.Height, hlg.ChromaLocation), SurfaceEncoding.Hlg),
            { Sdr10: { } sdr } => ((sdr.Width, sdr.Height, sdr.ChromaLocation), SurfaceEncoding.Sdr10),
            { Rgb16: { } rgb } => ((rgb.Width, rgb.Height, 0), SurfaceEncoding.Rgb16),
            _ => throw new InvalidDataException("The graphics presenter requires high-precision video.")
        };
        Configure(format, encoding);
        var deviceContext = context!;
        if (encoding == SurfaceEncoding.Rgb16)
        {
            deviceContext.UpdateSubresource<byte>(frame.Data.AsSpan(0, format.Width * format.Height * 8), luma!, rowPitch: (uint)format.Width * 8);
            return Redraw(hdrDisplay, horizontalSpan, verticalSpan, peakNits, alignLeading);
        }
        uint pitch = (uint)format.Width * 2;
        var bytes = frame.Data.AsSpan();
        int lumaLength = format.Width * format.Height * 2;
        deviceContext.UpdateSubresource<byte>(bytes[..lumaLength], luma!, rowPitch: pitch);
        deviceContext.UpdateSubresource<byte>(bytes.Slice(lumaLength, lumaLength / 2), chroma!, rowPitch: pitch);
        return Redraw(hdrDisplay, horizontalSpan, verticalSpan, peakNits, alignLeading);
    }

    internal bool Redraw(bool hdrDisplay, float horizontalSpan = 1, float verticalSpan = 1, float peakNits = 1000,
        bool alignLeading = false)
    {
        Presentation.Clear();
        if (activeFormat is not { } format) return false;
        var deviceContext = context!;
        float shiftX = format.ChromaLocation is 0 or 2 or 4 ? .5f / format.Width : 0;
        float shiftY = format.ChromaLocation switch { 2 or 3 => .5f / format.Height, 4 or 5 => -.5f / format.Height, _ => 0 };
        Vector2 span = DrawScaled is null ? new(horizontalSpan, verticalSpan) : Vector2.One;
        deviceContext.UpdateSubresource(new ShaderParameters(new(shiftX, shiftY), span,
            hdrDisplay ? 1 : 0, HdrDisplayInfo.ValidPeak(peakNits), alignLeading ? 1 : 0, (float)activeEncoding), constants!);
        deviceContext.OMSetRenderTargets(renderTarget!);
        deviceContext.RSSetViewport(new Viewport(0, 0, format.Width, format.Height));
        deviceContext.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        deviceContext.VSSetShader(vertexShader);
        deviceContext.PSSetShader(pixelShader);
        deviceContext.PSSetShaderResource(0, lumaView!);
        deviceContext.PSSetShaderResource(1, chromaView!);
        deviceContext.PSSetSampler(0, sampler);
        deviceContext.PSSetConstantBuffer(0, constants);
        deviceContext.Draw(3, 0);
        if (DrawScaled is { } scale)
        {
            deviceContext.UnsetRenderTargets();
            using var buffer = swapChain!.GetBuffer<ID3D11Texture2D>(0);
            if (scale(device!, buffer) is { } presented) return presented;
            DrawScaled = null;
            return Redraw(hdrDisplay, horizontalSpan, verticalSpan, peakNits, alignLeading);
        }
        if (!attached)
        {
            Attach(panel, swapChain!.NativePointer);
            attached = true;
        }
        var scaleToPanel = new Vector2((float)panel.Width / format.Width, (float)panel.Height / format.Height);
        if (scaleToPanel.X > 0 && scaleToPanel.Y > 0 && scaleToPanel != outputScale)
        {
            swapChain!.MatrixTransform = Matrix3x2.CreateScale(scaleToPanel);
            outputScale = scaleToPanel;
        }
        return Presentation.Present(swapChain!, SyncToRefresh);
    }

    internal bool RetryPresent() => swapChain is not null && Presentation.Retry(swapChain, SyncToRefresh);

    private void EnsureDevice(nint window)
    {
        nint monitor = MonitorFromWindow(window, 2);
        if (device is not null && monitor == deviceMonitor) return;
        if (device is not null) Dispose();
        using var adapter = FindAdapter(monitor);
        D3D11CreateDevice(adapter, adapter is null ? DriverType.Hardware : DriverType.Unknown, DeviceCreationFlags.BgraSupport,
            [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0], out device, out _, out context).CheckError();
        vertexShader = device!.CreateVertexShader(Compiler.Compile(Shader, "Vertex", "HLG", "vs_5_0").Span);
        pixelShader = device.CreatePixelShader(Compiler.Compile(Shader, "Pixel", "HLG", "ps_5_0").Span);
        sampler = device.CreateSamplerState(SamplerDescription.LinearClamp);
        constants = device.CreateBuffer((uint)Marshal.SizeOf<ShaderParameters>(), BindFlags.ConstantBuffer);
        deviceMonitor = monitor;
    }

    // Create the presenter on the adapter that owns the viewer's current display.
    private static IDXGIAdapter1? FindAdapter(nint monitor)
    {
        using var factory = CreateDXGIFactory1<IDXGIFactory1>();
        for (uint index = 0; factory.EnumAdapters1(index, out var adapter).Success; index++)
        {
            bool selected = false;
            try
            {
                for (uint outputIndex = 0; adapter!.EnumOutputs(outputIndex, out var output).Success; outputIndex++)
                {
                    using (output)
                    {
                        if (output!.Description.Monitor != monitor) continue;
                        selected = true;
                        return adapter;
                    }
                }
            }
            finally { if (!selected) adapter?.Dispose(); }
        }
        return null;
    }

    private void Configure((int Width, int Height, int ChromaLocation) format, SurfaceEncoding encoding = SurfaceEncoding.Hlg)
    {
        bool rgb16 = encoding == SurfaceEncoding.Rgb16;
        if (activeFormat is { } old && old.Width == format.Width && old.Height == format.Height &&
            (activeEncoding == SurfaceEncoding.Rgb16) == rgb16)
        {
            activeFormat = format;
            activeEncoding = encoding;
            return;
        }
        Clear();
        using var dxgiDevice = device!.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();
        var description = new SwapChainDescription1
        {
            Width = (uint)format.Width, Height = (uint)format.Height, Format = Format.R16G16B16A16_Float,
            SampleDescription = new(1, 0), BufferUsage = Usage.RenderTargetOutput | Usage.ShaderInput, BufferCount = 2,
            Scaling = Scaling.Stretch, SwapEffect = SwapEffect.FlipSequential, AlphaMode = AlphaMode.Ignore
        };
        IDXGISwapChain1 composition;
        try { composition = factory.CreateSwapChainForComposition(device, description); }
        catch (Exception error) when (IsGraphicsError(error))
        {
            // Keep standard HDR playback available on adapters that cannot sample a back buffer.
            description.BufferUsage = Usage.RenderTargetOutput;
            composition = factory.CreateSwapChainForComposition(device, description);
        }
        using var ownedComposition = composition;
        swapChain = composition.QueryInterface<IDXGISwapChain3>();
        var colorSpaceSupport = swapChain.CheckColorSpaceSupport(ScRgb);
        if (!colorSpaceSupport.HasFlag(SwapChainColorSpaceSupportFlags.Present))
            throw new InvalidOperationException("The graphics device cannot present scRGB video.");
        swapChain.SetColorSpace1(ScRgb);
        using var buffer = swapChain.GetBuffer<ID3D11Texture2D>(0);
        renderTarget = device.CreateRenderTargetView(buffer);
        luma = device.CreateTexture2D(new(rgb16 ? Format.R16G16B16A16_UNorm : Format.R16_UNorm, (uint)format.Width, (uint)format.Height,
            1, 1, BindFlags.ShaderResource));
        chroma = device.CreateTexture2D(new(Format.R16G16_UNorm, (uint)format.Width / 2, (uint)format.Height / 2,
            1, 1, BindFlags.ShaderResource));
        lumaView = device.CreateShaderResourceView(luma);
        chromaView = device.CreateShaderResourceView(chroma);
        activeFormat = format;
        activeEncoding = encoding;
    }

    internal void Clear()
    {
        Presentation.Clear();
        try
        {
            if (attached) Attach(panel, 0);
        }
        finally
        {
            attached = false;
            outputScale = default;
            activeFormat = null;
            context?.ClearState();
            renderTarget?.Dispose(); renderTarget = null;
            lumaView?.Dispose(); lumaView = null;
            chromaView?.Dispose(); chromaView = null;
            luma?.Dispose(); luma = null;
            chroma?.Dispose(); chroma = null;
            swapChain?.Dispose(); swapChain = null;
        }
    }

    public void Dispose()
    {
        try { Clear(); }
        catch (Exception exception) when (IsGraphicsError(exception)) { }
        constants?.Dispose(); constants = null;
        sampler?.Dispose(); sampler = null;
        pixelShader?.Dispose(); pixelShader = null;
        vertexShader?.Dispose(); vertexShader = null;
        context?.Dispose(); context = null;
        device?.Dispose(); device = null;
        deviceMonitor = 0;
    }

    internal static unsafe void Attach(SwapChainPanel panel, nint swapChainPointer)
    {
        var inspectable = ((IWinRTObject)panel).NativeObject.ThisPtr;
        Guid iid = SwapChainPanelNative;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(inspectable, in iid, out nint native));
        try
        {
            // ISwapChainPanelNative derives from IUnknown and adds SetSwapChain.
            var setSwapChain = (delegate* unmanaged[Stdcall]<nint, nint, int>)(*(nint**)native)[3];
            Marshal.ThrowExceptionForHR(setSwapChain(native, swapChainPointer));
            GC.KeepAlive(panel);
        }
        finally { Marshal.Release(native); }
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct ShaderParameters(Vector2 ChromaShift, Vector2 Span, float HdrDisplay,
        float PeakNits, float AlignLeading, float Encoding);

    // BT.2100 HLG display rendering, converted to scRGB at 80 cd/m² per unit.
    internal const string Shader = """
        Texture2D<float4> luminance : register(t0);
        Texture2D<float2> chroma : register(t1);
        SamplerState videoSampler : register(s0);
        cbuffer Video : register(b0) {
            float2 chromaShift;
            float2 pictureSpan;
            float hdrDisplay;
            float peakNits;
            float alignLeading;
            float encoding;
        };

        struct VertexOutput {
            float4 position : SV_Position;
            float2 uv : TEXCOORD;
        };

        VertexOutput Vertex(uint id : SV_VertexID) {
            VertexOutput output;
            output.uv = float2((id << 1) & 2, id & 2);
            output.position = float4(output.uv * float2(2, -2) + float2(-1, 1), 0, 1);
            return output;
        }

        float3 InverseHlg(float3 signal) {
            const float a = 0.17883277;
            const float b = 0.28466892;
            const float c = 0.55991073;
            return lerp(signal * signal / 3.0, (exp((signal - c) / a) + b) / 12.0, step(0.5, signal));
        }

        float3 Linear709(float3 signal) {
            signal = saturate(signal);
            return lerp(signal / 4.5, pow((signal + 0.099) / 1.099, 1.0 / 0.45), step(0.081, signal));
        }

        float4 Pixel(VertexOutput input) : SV_Target {
            float2 uv = input.uv * pictureSpan + (alignLeading > 0.5 ? 0 : (1.0 - pictureSpan) * 0.5);
            if (encoding == 1) return float4(Linear709(luminance.Sample(videoSampler, uv).rgb), 1);
            float y = (luminance.Sample(videoSampler, uv).r * (65535.0 / 64.0) - 64.0) / 876.0;
            float2 cbcr = (chroma.Sample(videoSampler, uv + chromaShift) * (65535.0 / 64.0) - 512.0) / 896.0;
            if (encoding == 2) {
                float3 signal = y + float3(1.5748 * cbcr.y, -0.187324 * cbcr.x - 0.468124 * cbcr.y, 1.8556 * cbcr.x);
                return float4(Linear709(signal), 1);
            }
            const float3 weights = float3(0.2627, 0.6780, 0.0593);
            float red = y + 1.4746 * cbcr.y;
            float blue = y + 1.8814 * cbcr.x;
            float green = (y - weights.x * red - weights.z * blue) / weights.y;
            float3 scene = InverseHlg(saturate(float3(red, green, blue)));
            float sceneLuma = dot(scene, weights);
            float peak = hdrDisplay > 0.5 && peakNits > 0 ? peakNits : 1000.0;
            // BT.2100-3 Table 5, Note 5f: adapt HLG system gamma to the display's peak.
            float gamma = peak >= 400.0 && peak <= 2000.0
                ? 1.2 + 0.42 * log10(peak / 1000.0)
                : 1.2 * pow(1.111, log2(peak / 1000.0));
            float3 display = scene * pow(max(sceneLuma, 1e-10), gamma - 1.0);
            const float3x3 toRec709 = {
                 1.660491, -0.587641, -0.072850,
                -0.124550,  1.132900, -0.008349,
                -0.018151, -0.100579,  1.118730
            };
            float3 rgb = mul(toRec709, display);
            if (hdrDisplay > 0.5) return float4(rgb * (peak / 80.0), 1);

            // Compress highlights on SDR while keeping the RGB ratios and fitting the output gamut.
            float relativeLuma = dot(display, weights) * (1000.0 / 203.0);
            float3 mapped = max(0, rgb * (1000.0 / 203.0) * ((1 + relativeLuma / 25.0) / (1 + relativeLuma)));
            return float4(mapped / max(1.0, max(mapped.r, max(mapped.g, mapped.b))), 1);
        }
        """;
}
