using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Sill.Windows.Video;
using Sill.Windows.Viewer;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class SdrPrecisionTests
{
    internal static void Run()
    {
        byte[] rgba = new byte[32], bottomUp = new byte[16], topDown = new byte[16];
        for (int x = 0; x < 2; x++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(rgba.AsSpan(x * 8), 65535);
            BinaryPrimitives.WriteUInt16LittleEndian(rgba.AsSpan(16 + x * 8 + 4), 65535);
        }
        new Rgb16VideoFormat(2, 2).ConvertToBgra(rgba, bottomUp);
        new Rgb16VideoFormat(2, 2).ConvertToBgra(rgba, topDown, bottomUp: false);
        Check(bottomUp[0] == 255 && bottomUp[2] == 0 && bottomUp[10] == 255 &&
            topDown[0] == 0 && topDown[2] == 255 && topDown[8] == 255, "RGBA16 fallback converts RGB order and explicit row orientation");
        Check(Math.Abs(Rgb16VideoFormat.ToLinear(.5) - .2595894) < .000001, "SDR transfer follows BT.709");
    }

    internal static async Task RunFfmpegAsync(string ffmpeg)
    {
        await CheckRgbChromaAsync(ffmpeg);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        const int width = 1024, height = 16;
        var start = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in new[] { "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i",
            "nullsrc=size=1024x16,format=yuv444p10le,geq=lum='64+876*X/(W-1)':cb=512:cr=512",
            "-frames:v", "1", "-c:v", "libx265", "-preset", "ultrafast", "-tune", "zerolatency", "-pix_fmt", "yuv444p10le",
            "-x265-params", "info=0:aud=1:repeat-headers=1:lossless=1:pools=1:frame-threads=1:log-level=error:colorprim=bt709:transfer=bt709:colormatrix=bt709:range=limited",
            "-f", "hevc", "pipe:1" }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Could not start synthetic precision encoder.");
        using var kill = timeout.Token.Register(() => { try { process.Kill(true); } catch (InvalidOperationException) { } });
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        using var bytes = new MemoryStream();
        await process.StandardOutput.BaseStream.CopyToAsync(bytes, timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        Check(process.ExitCode == 0, await errors);
        var packets = new List<EncodedVideoFrame>();
        var parser = new HevcAnnexBReader();
        void Add(byte[] payload, bool key, byte[]? config) => packets.Add(new(payload, key, 1, config));
        parser.Append(bytes.ToArray(), Add); parser.Complete(Add);
        var configuration = HevcConfiguration.Parse(packets[0].ParameterSets!)!;
        Check(configuration is { Hlg: null, Sdr10: null, UnsupportedHdr: false, Rgb16: { Width: width, Height: height } }, "SDR10 444 SPS selects high precision RGB");
        var decoded = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var decoder = new HevcViewerDecoder(ffmpeg, frame =>
        {
            using (frame) decoded.TrySetResult(frame.Data.AsSpan(0, width * height * 8).ToArray());
        }, timeout.Token, null, hardwareAcceleration: false, rgb16: configuration.Rgb16);
        await decoder.WriteAsync(configuration.AnnexB, timeout.Token, endOfFrame: false);
        foreach (var packet in packets)
        {
            Check(configuration.TryReadFrame(packet.Payload, packet.IsKeyframe, out var frame), "precision gradient NAL framing");
            await decoder.WriteAsync(frame, timeout.Token);
        }
        decoder.CompleteInput();
        byte[] rgb = await decoded.Task.WaitAsync(timeout.Token);
        var codes = Enumerable.Range(0, width).Select(x => BinaryPrimitives.ReadUInt16LittleEndian(rgb.AsSpan(x * 8))).Distinct().Count();
        Check(codes > 700, "SDR10 decode retains more than 256 distinct RGB levels");
        DrawAndCheck(rgb, width, height);
        Console.WriteLine("PASS SDR10 4:4:4 lossless decode to RGBA16, BT.709 transfer, adjacent levels in FP16 offscreen output, and BGRA fallback");
    }

    private static async Task CheckRgbChromaAsync(string ffmpeg)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        // This is the same packed BGRA input used by the Windows capture worker.
        // Alternating single-pixel red and blue columns cannot survive a 4:2:0 intermediate.
        byte[] rgb = new byte[128 * 72 * 4];
        for (int i = 0; i < 128 * 72; i++) { rgb[i * 4 + ((i & 1) == 0 ? 2 : 0)] = 255; rgb[i * 4 + 3] = 255; }
        await using var source = new FfmpegVideoSource(ffmpeg, new(CaptureTargetKind.Window, 1), new(128, 72, 15, 500_000, Chroma444: true));
        var start = source.BuildEncoderStartInfo();
        int parameters = start.ArgumentList.IndexOf("-x265-params");
        start.ArgumentList[parameters + 1] += ":lossless=1";
        using var process = Process.Start(start) ?? throw new IOException("Could not start RGB chroma encoder.");
        using var kill = timeout.Token.Register(() => { try { process.Kill(true); } catch (InvalidOperationException) { } });
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        using var encoded = new MemoryStream();
        var reading = process.StandardOutput.BaseStream.CopyToAsync(encoded, timeout.Token);
        await process.StandardInput.BaseStream.WriteAsync(rgb, timeout.Token); process.StandardInput.Dispose();
        await reading; await process.WaitForExitAsync(timeout.Token);
        Check(process.ExitCode == 0, await errors);
        var frames = new List<EncodedVideoFrame>();
        var parser = new HevcAnnexBReader();
        void Add(byte[] bytes, bool key, byte[]? config) => frames.Add(new(bytes, key, 1, config));
        parser.Append(encoded.ToArray(), Add); parser.Complete(Add);
        var format = HevcConfiguration.Parse(frames[0].ParameterSets!)!;
        Check(format.Chroma444 && format.BitDepth == 8, "packed Windows RGB input encodes native 444");
        var result = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var decoder = new HevcViewerDecoder(ffmpeg, frame =>
        {
            using (frame) result.TrySetResult(frame.Data.AsSpan(0, 128 * 4).ToArray());
        }, timeout.Token, null, hardwareAcceleration: false);
        await decoder.WriteAsync(format.AnnexB, timeout.Token, endOfFrame: false);
        foreach (var frame in frames)
        {
            Check(format.TryReadFrame(frame.Payload, frame.IsKeyframe, out var bytes), "RGB stripe frame is valid");
            await decoder.WriteAsync(bytes, timeout.Token);
        }
        decoder.CompleteInput();
        byte[] pixels = await result.Task.WaitAsync(timeout.Token);
        Check(pixels[2] > 240 && pixels[0] < 12 && pixels[4] > 240 && pixels[6] < 12,
            "single-pixel RGB color stripes preserve native 444 without a subsampled intermediate");
    }

    internal static void DrawAndCheck(byte[] rgb, int width, int height, bool hlg = false)
    {
        D3D11.D3D11CreateDevice(null, DriverType.Warp, DeviceCreationFlags.None, [FeatureLevel.Level_11_0], out var device, out _, out var context).CheckError();
        using var graphics = device!; using var draw = context!;
        using var vertex = graphics.CreateVertexShader(Compiler.Compile(HdrViewerSurface.Shader, "Vertex", "SDR precision", "vs_5_0").Span);
        using var pixel = graphics.CreatePixelShader(Compiler.Compile(HdrViewerSurface.Shader, "Pixel", "SDR precision", "ps_5_0").Span);
        using var sampler = graphics.CreateSamplerState(SamplerDescription.PointClamp);
        using var constants = graphics.CreateBuffer(32, BindFlags.ConstantBuffer);
        using var source = graphics.CreateTexture2D(new(hlg ? Format.R16_UNorm : Format.R16G16B16A16_UNorm, (uint)width, (uint)height, 1, 1, BindFlags.ShaderResource));
        using var sourceView = graphics.CreateShaderResourceView(source);
        using var chroma = hlg ? graphics.CreateTexture2D(new(Format.R16G16_UNorm, (uint)width / 2, (uint)height / 2, 1, 1, BindFlags.ShaderResource)) : null;
        using var chromaView = chroma is null ? null : graphics.CreateShaderResourceView(chroma);
        using var target = graphics.CreateTexture2D(new(Format.R16G16B16A16_Float, (uint)width, (uint)height, 1, 1, BindFlags.RenderTarget));
        using var view = graphics.CreateRenderTargetView(target);
        using var staging = graphics.CreateTexture2D(new(Format.R16G16B16A16_Float, (uint)width, (uint)height, 1, 1, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read));
        draw.UpdateSubresource<byte>(rgb.AsSpan(0, width * height * (hlg ? 2 : 8)), source, rowPitch: (uint)width * (hlg ? 2u : 8u));
        if (hlg) draw.UpdateSubresource<byte>(rgb.AsSpan(width * height * 2, width * height), chroma!, rowPitch: (uint)width * 2);
        draw.UpdateSubresource<float>(new float[] { 0, 0, 1, 1, hlg ? 1 : 0, 1000, 0, hlg ? 0 : 1 }, constants);
        draw.OMSetRenderTargets(view); draw.RSSetViewport(new Viewport(0, 0, width, height));
        draw.IASetPrimitiveTopology(PrimitiveTopology.TriangleList); draw.VSSetShader(vertex); draw.PSSetShader(pixel);
        draw.PSSetShaderResource(0, sourceView); draw.PSSetSampler(0, sampler); draw.PSSetConstantBuffer(0, constants);
        if (chromaView != null) draw.PSSetShaderResource(1, chromaView);
        draw.Draw(3, 0); draw.CopyResource(staging, target);
        var mapped = draw.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            if (hlg)
            {
                Check(Read(width - 1) > 12 && Read(width * 3 / 4) > 2, "decoded Main10 HLG gradient retains HDR headroom in the actual FP16 presenter");
                return;
            }
            var values = new HashSet<ushort>();
            for (int x = 0; x < width; x++) values.Add((ushort)Marshal.ReadInt16(mapped.DataPointer, x * 8));
            float left = Read(511), right = Read(512);
            Check(values.Count > 700 && right > left && right - left < .003, "FP16 presentation distinguishes adjacent 10-bit levels");
            Check(Math.Abs(Read(0)) < .002 && Read(width - 1) > .99 && Math.Abs(Read(512) - Rgb16VideoFormat.ToLinear(
                BinaryPrimitives.ReadUInt16LittleEndian(rgb.AsSpan(512 * 8)) / 65535d)) < .001, "FP16 presenter preserves SDR range and correct transfer");
            float Read(int x) => (float)BitConverter.UInt16BitsToHalf((ushort)Marshal.ReadInt16(mapped.DataPointer, x * 8));
        }
        finally { draw.Unmap(staging, 0); }
    }
}
