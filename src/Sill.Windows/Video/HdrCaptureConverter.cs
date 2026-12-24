using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Sill.Windows.Video;

/// <summary>Converts linear scRGB capture to full-range BT.2020 HLG RGB for Main 10 encoding.</summary>
internal sealed class HdrCaptureConverter : IDisposable
{
    private readonly ID3D11Device device;
    private readonly ID3D11DeviceContext context;
    private readonly ID3D11Texture2D output, staging;
    private ID3D11RenderTargetView? target;
    private ID3D11VertexShader? vertex;
    private ID3D11PixelShader? pixel;
    private ID3D11SamplerState? sampler;
    private ID3D11Texture2D? sampleable;
    private readonly int width, height;
    private readonly bool highPrecision, hlg;

    internal HdrCaptureConverter(ID3D11Device device, ID3D11DeviceContext context, int width, int height, bool hlg = true,
        bool highPrecision = false)
    {
        this.device = device; this.context = context; this.width = width; this.height = height;
        this.highPrecision = highPrecision || hlg;
        this.hlg = hlg;
        var format = this.highPrecision ? Format.R16G16B16A16_UNorm : Format.B8G8R8A8_UNorm;
        output = device.CreateTexture2D(new(format, (uint)width, (uint)height, 1, 1, BindFlags.RenderTarget));
        try
        {
            staging = device.CreateTexture2D(new(format, (uint)width, (uint)height, 1, 1,
                BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read));
        }
        catch { Dispose(); throw; }
    }

    internal unsafe void Convert(ID3D11Texture2D source, byte[] destination)
    {
        var input = source.Description;
        if (input.Format != (highPrecision ? Format.R16G16B16A16_Float : Format.B8G8R8A8_UNorm))
            throw new InvalidOperationException("Unexpected Windows capture surface format.");
        int stride = width * (highPrecision ? 8 : 4);
        if (destination.Length != checked(stride * height)) throw new ArgumentException("Unexpected capture frame size.", nameof(destination));
        // A native-size SDR frame is already in encoder order. Avoid a shader compile
        // on every window switch and a full-screen draw on every frame.
        if (!highPrecision && input.Width == width && input.Height == height)
            context.CopyResource(staging, source);
        else
        {
            Draw(source, input);
            context.CopyResource(staging, output);
        }
        context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var mapped).CheckError();
        try
        {
            for (int y = 0; y < height; y++)
                new ReadOnlySpan<byte>((void*)(mapped.DataPointer + y * (nint)mapped.RowPitch), stride)
                    .CopyTo(destination.AsSpan(y * stride, stride));
        }
        finally { context.Unmap(staging, 0); }
    }

    private void Draw(ID3D11Texture2D source, Texture2DDescription input)
    {
        target ??= device.CreateRenderTargetView(output);
        vertex ??= device.CreateVertexShader(Compiler.Compile(Shader, "Vertex", "HDR capture", "vs_5_0").Span);
        pixel ??= device.CreatePixelShader(Compiler.Compile(Shader, hlg ? "Pixel" : highPrecision ? "SdrHighPrecisionPixel" : "SdrPixel", "Window capture", "ps_5_0").Span);
        sampler ??= device.CreateSamplerState(SamplerDescription.LinearClamp);
        if ((input.BindFlags & BindFlags.ShaderResource) == 0)
        {
            // Desktop Duplication can supply textures without a shader binding.
            if (sampleable is null || sampleable.Description.Width != input.Width || sampleable.Description.Height != input.Height)
            {
                sampleable?.Dispose();
                sampleable = device.CreateTexture2D(new(input.Format, input.Width, input.Height, 1, 1, BindFlags.ShaderResource));
            }
            context.CopyResource(sampleable, source);
            source = sampleable;
        }
        using var view = device.CreateShaderResourceView(source);
        context.OMSetRenderTargets(target);
        context.RSSetViewport(new Viewport(0, 0, width, height));
        context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        context.VSSetShader(vertex); context.PSSetShader(pixel);
        context.PSSetShaderResource(0, view); context.PSSetSampler(0, sampler);
        context.Draw(3, 0);
        context.PSSetShaderResource(0, null!);
        context.OMSetRenderTargets((ID3D11RenderTargetView)null!);
    }

    public void Dispose()
    {
        sampleable?.Dispose(); sampler?.Dispose(); pixel?.Dispose(); vertex?.Dispose(); target?.Dispose();
        staging?.Dispose(); output.Dispose();
    }

    // Inverse of BT.2100 HLG display rendering at its 1000 cd/m² reference peak.
    // Windows scRGB uses linear Rec.709 primaries and 80 cd/m² per unit.
    internal const string Shader = """
        Texture2D<float4> picture : register(t0);
        SamplerState captureSampler : register(s0);
        struct VertexOutput { float4 position : SV_Position; float2 uv : TEXCOORD; };
        VertexOutput Vertex(uint id : SV_VertexID) {
            VertexOutput o;
            o.uv = float2((id << 1) & 2, id & 2);
            o.position = float4(o.uv * float2(2, -2) + float2(-1, 1), 0, 1);
            return o;
        }
        float3 Hlg(float3 scene) {
            const float a = 0.17883277, b = 0.28466892, c = 0.55991073;
            return lerp(sqrt(3 * scene), a * log(max(12 * scene - b, 1e-10)) + c, step(1.0 / 12.0, scene));
        }
        float4 Pixel(VertexOutput input) : SV_Target {
            float3 rgb = picture.Sample(captureSampler, input.uv).rgb;
            const float3x3 toRec2020 = {
                .627404, .329283, .043313,
                .069097, .919540, .011362,
                .016391, .088013, .895595
            };
            float3 display = max(0, mul(toRec2020, rgb) * (80.0 / 1000.0));
            float luma = dot(display, float3(.2627, .6780, .0593));
            float3 scene = display * pow(max(luma, 1e-10), (1.0 / 1.2) - 1.0);
            return float4(saturate(Hlg(max(scene, 0))), 1);
        }
        float4 SdrPixel(VertexOutput input) : SV_Target {
            return float4(picture.Sample(captureSampler, input.uv).rgb, 1);
        }
        float4 SdrHighPrecisionPixel(VertexOutput input) : SV_Target {
            float3 linearRgb = saturate(picture.Sample(captureSampler, input.uv).rgb);
            float3 signal = lerp(linearRgb * 4.5, 1.099 * pow(linearRgb, 0.45) - 0.099, step(0.018, linearRgb));
            return float4(saturate(signal), 1);
        }
        """;
}
