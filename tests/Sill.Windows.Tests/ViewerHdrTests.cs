using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Video;
using Sill.Windows.Viewer;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class ViewerHdrTests
{
    internal static void Run()
    {
        var window = new RemoteWindow(7, "Document", "Editor", "app.editor");
        var idle = new RemoteCatalog("Host", [window], false, 1,
            JsonSerializer.SerializeToElement(new SourceChoice(SourceKind.None).ToWire()), DesktopDisplayNames: ["Screen"]);
        var original = idle with { Active = JsonSerializer.SerializeToElement(new SourceChoice(SourceKind.Window, 7).ToWire()) };
        Check(idle.ResumeAfterReconnect(original)?.Id == 7 &&
            (idle with { Windows = [window with { BundleID = "app.other" }] }).ResumeAfterReconnect(original) is null &&
            (idle with { Locked = true }).ResumeAfterReconnect(original) is null &&
            original.ResumeAfterReconnect(original) is null, "SDR reconnect only resumes the same unlocked idle app");
        var screen = idle with { Active = JsonSerializer.SerializeToElement(new SourceChoice(SourceKind.Desktop).ToWire()) };
        Check(idle.ResumeAfterReconnect(screen)?.Kind == SourceKind.Desktop &&
            idle.ResumeAfterReconnect(screen with { DesktopVirtual = 1 }) is null &&
            idle.ResumeAfterReconnect(screen with { DesktopDisplays = 2 }) is null &&
            (idle with { DesktopDisplayNames = ["Other"] }).ResumeAfterReconnect(screen) is null,
            "SDR reconnect never guesses a replacement desktop");
        Check(ViewerHdrStatus.Describe(ViewerHdrCapability.Requested, true, null, true)
            .Contains("Waiting", StringComparison.Ordinal) &&
            ViewerHdrStatus.Describe(ViewerHdrCapability.Requested, true, false, true)
            .Contains("selected SDR", StringComparison.Ordinal), "HDR negotiation never implies an HDR stream");
        Check(ViewerHdrStatus.Describe(ViewerHdrCapability.Requested, false, true, false)
            .Contains("tone-mapped", StringComparison.Ordinal), "actual HDR stream reports SDR display conversion despite a changed preference");
        foreach (var (capability, detail) in new[] { (ViewerHdrCapability.DisplaySdr, "Windows Settings"),
                     (ViewerHdrCapability.PresenterUnavailable, "start HDR playback"), (ViewerHdrCapability.DecoderUnavailable, "FFmpeg") })
        {
            string explanation = ViewerHdrStatus.Describe(capability, true, false, false);
            Check(explanation.StartsWith("Playing SDR.", StringComparison.Ordinal) && explanation.Contains(detail, StringComparison.Ordinal),
                "local HDR failures explain the SDR fallback");
        }
        Check(HdrDisplayInfo.ValidPeak(float.NaN) == 1000 && HdrDisplayInfo.ValidPeak(0) == 1000 &&
            HdrDisplayInfo.ValidPeak(600) == 600 && HdrDisplayInfo.ValidPeak(float.PositiveInfinity) == 1000,
            "invalid display luminance uses the HLG reference peak");
        using var hdrHello = JsonDocument.Parse(ViewerClient.EncodeHello(true));
        using var sdrHello = JsonDocument.Parse(ViewerClient.EncodeHello(false));
        Check(hdrHello.RootElement.GetProperty("videoHDR").GetString() == "hevc-main10-hlg" &&
            !hdrHello.RootElement.TryGetProperty("videoHdr", out _) &&
            !sdrHello.RootElement.TryGetProperty("videoHDR", out _) &&
            sdrHello.RootElement.GetProperty("protocol").GetInt32() == 1, "HDR hello capability and SDR omission");

        byte[] fixture = Convert.FromBase64String(HevcViewerDecoder.HdrProbeFrame);
        var packet = ParsePackets(fixture).Single();
        var format = HevcConfiguration.Parse(packet.ParameterSets!);
        Check(format is { Hlg: { Width: 16, Height: 16 }, UnsupportedHdr: false }, "Main 10 HLG profile and VUI metadata");
        Check(format!.TryReadFrame((byte[])packet.Payload.Clone(), true, out _), "HLG fixture random-access flag");
        byte[] truncated = packet.ParameterSets![..^1];
        Check(HevcConfiguration.Parse(truncated) is null, "truncated parameter set rejection");

        foreach (byte prefix in new byte[] { 1, 2, 4 })
        {
            var config = HevcConfiguration.Parse([prefix, 3, 0, 2, 64, 1, 0, 2, 66, 1, 0, 2, 68, 1]);
            byte[] message = new byte[prefix + 4];
            message[prefix - 1] = 4;
            message[prefix] = 38;
            message[prefix + 1] = 1;
            message[prefix + 2] = 128;
            Check(config!.TryReadFrame(message, true, out byte[] frame) &&
                frame.SequenceEqual(new byte[] { 0, 0, 0, 1, 38, 1, 128, 0 }), "supports HEVC NAL prefixes");
            message[prefix - 1] = 4;
            message[prefix] = 2;
            Check(!config.TryReadFrame(message, true, out _), "rejects false keyframe flags");
            message[prefix + 1] = 0;
            Check(!config.TryReadFrame(message, false, out _), "rejects malformed HEVC NAL headers");
        }

        var recovery = new ViewerKeyframeRecovery();
        recovery.AwaitKeyframe(100);
        recovery.AwaitKeyframe(900);
        Check(!recovery.TryRequest(1099) && recovery.TryRequest(1100), "repeated headers cannot delay a missing keyframe request");
        recovery.ReportKeyframe();
        recovery = new ViewerKeyframeRecovery();
        recovery.ReportDamage(3000);
        Check(recovery.TryRequest(3000) && !recovery.TryRequest(6999) &&
            recovery.TryRequest(7000) && recovery.NextRequest == 15000, "keyframe recovery backs off while waiting");
        recovery.ReportKeyframe();
        recovery.ReportRoundTrip(2000);
        recovery.ReportDamage(7100);
        Check(!recovery.TryRequest(8999) && recovery.TryRequest(9000) && recovery.NextRequest == 17000,
            "keyframe recovery observes minimum interval and round-trip delay");

        var fit = ViewerWindow.GetHdrLayout(ViewerPictureSize.Fit, 1920, 1080, 1000, 1000, 1);
        var fill = ViewerWindow.GetHdrLayout(ViewerPictureSize.Fill, 1920, 1080, 1000, 1000, 1);
        var pixels = ViewerWindow.GetHdrLayout(ViewerPictureSize.ActualPixels, 1920, 1080, 1000, 1000, 2);
        Check(Math.Abs(fit.Width - 1000) < .0001 && Math.Abs(fit.Height - 562.5) < .0001 &&
            fit.HorizontalSpan == 1 && fit.VerticalSpan == 1 && fill is (1000, 1000, .5625f, 1) && pixels is (960, 540, 1, 1),
            "HDR fit, fill and physical pixel layout");
        RunShader();
    }

    internal static async Task RunFfmpegAsync(string ffmpeg)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = deadline.Token;
        Check(await HevcViewerDecoder.SupportsHdrAsync(ffmpeg, ct), "FFmpeg decodes Main 10 to P010");
        var sdr = await EncodeAsync(ffmpeg, false, ct);
        var hdr = await EncodeAsync(ffmpeg, true, ct);
        await CheckHdrTestSessionAsync(ffmpeg, hdr[0], ct);
        var pq = await EncodeAsync(ffmpeg, true, ct, "smpte2084");
        var sdrWide = await EncodeAsync(ffmpeg, true, ct, "bt709");
        Check(HevcConfiguration.Parse(sdrWide[0].ParameterSets!) is { Hlg: null, UnsupportedHdr: false, Rgb16: null },
            "wide-gamut SDR uses decoder fallback rather than the BT.709 RGB presenter");
        Check(HevcConfiguration.Parse(pq[0].ParameterSets!) is { Hlg: null, UnsupportedHdr: true }, "unsupported PQ requires color handling");
        var hlg8 = await EncodeAsync(ffmpeg, false, ct, "arib-std-b67");
        var pq8 = await EncodeAsync(ffmpeg, false, ct, "smpte2084");
        Check(HevcConfiguration.Parse(hlg8[0].ParameterSets!) is { Hlg: null, UnsupportedHdr: true } &&
            HevcConfiguration.Parse(pq8[0].ParameterSets!) is { Hlg: null, UnsupportedHdr: true },
            "unsupported eight-bit HDR transfer metadata cannot pass through the SDR path");
        await CheckTenBitGradientAsync(ffmpeg, ct);

        bool expectedHdr = false;
        var received = Channel.CreateBounded<(bool Hdr, int Width, int Height)>(new BoundedChannelOptions(16)
        {
            FullMode = BoundedChannelFullMode.DropOldest
        });
        int clears = 0;
        await using var decoder = new ViewerVideoSession(ffmpeg, frame =>
        {
            using var ownedFrame = frame;
            if (frame.Hlg is { } format)
            {
                int firstSample = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(frame.Data);
                Check((firstSample & 63) == 0, "raw HDR frame retains aligned 10-bit samples");
                received.Writer.TryWrite((true, format.Width, format.Height));
            }
            else
            {
                Check(frame.Bgra is not null, "SDR frames use raw BGRA pixels");
                received.Writer.TryWrite((false, frame.Bgra!.Value.Width, frame.Bgra.Value.Height));
            }
        }, () => Interlocked.Increment(ref clears), true, ct);

        await SendAsync(sdr);
        await WaitForFrameAsync();
        int before = Volatile.Read(ref clears);
        Check(await decoder.ConfigureAsync(sdr[0].ParameterSets!) && before == Volatile.Read(ref clears), "identical configuration leaves the picture in place");
        expectedHdr = true;
        await SendAsync(hdr);
        await WaitForFrameAsync();
        Check(Volatile.Read(ref clears) == before + 1, "SDR to HDR clears the previous stream");
        expectedHdr = false;
        await SendAsync(sdr);
        await WaitForFrameAsync();
        Check(Volatile.Read(ref clears) == before + 2, "HDR to SDR clears the previous stream");
        Check(await decoder.WriteAsync([0, 0, 0, 99, 0], false, ct) == false && Volatile.Read(ref clears) == before + 3,
            "malformed frame clears the picture and requires recovery");
        while (received.Reader.TryRead(out _)) { }
        Check(await decoder.ConfigureAsync(sdr[0].ParameterSets!) &&
            await decoder.WriteAsync((byte[])sdr[1].Payload.Clone(), false, ct) is null,
            "recovery ignores delta frames until random access");
        await SendAsync(sdr);
        await WaitForFrameAsync();

        await decoder.ChangeSourceAsync(true);
        Check(await decoder.WriteAsync((byte[])sdr[1].Payload.Clone(), false, ct) is null,
            "a new source cannot use the previous reference picture");
        await SendAsync(sdr);
        await WaitForFrameAsync();

        await using var sdrOnly = new ViewerVideoSession(ffmpeg, frame => frame.Dispose(), () => { }, false, ct);
        Check(!await sdrOnly.ConfigureAsync(hdr[0].ParameterSets!) && await sdrOnly.ConfigureAsync(sdr[0].ParameterSets!),
            "SDR-only viewer rejects unsolicited HDR and accepts SDR");

        async Task SendAsync(EncodedVideoFrame[] packets)
        {
            Check(await decoder.ConfigureAsync(packets[0].ParameterSets!), "viewer accepts video configuration");
            foreach (var packet in packets)
            {
                if (packet.ParameterSets is not null)
                    Check(await decoder.ConfigureAsync(packet.ParameterSets), "viewer accepts repeated video configuration");
                Check(await decoder.WriteAsync((byte[])packet.Payload.Clone(), packet.IsKeyframe, ct) == true, "viewer accepts frames");
            }
        }

        async Task WaitForFrameAsync()
        {
            while (true)
            {
                var next = received.Reader.ReadAsync(ct).AsTask();
                var ended = await Task.WhenAny(next, decoder.Completion);
                await ended;
                var sample = await next;
                if (sample.Hdr == expectedHdr)
                {
                    Check((sample.Width, sample.Height) == (128, 72), "expected decoded frame dimensions");
                    return;
                }
            }
        }
    }

    private static async Task CheckHdrTestSessionAsync(string ffmpeg, EncodedVideoFrame hdr, CancellationToken ct)
    {
        using var host = HostIdentity.CreateEphemeral();
        using var viewer = HostIdentity.CreateEphemeral();
        using var pairing = new PairingManager(host, null, "HDR Test fixture");
        var hellos = Channel.CreateUnbounded<WireMessage>();
        var requests = Channel.CreateUnbounded<WireMessage>();
        bool receivedGoodbye = false;
        await using var server = new LanServer(host, pairing, async (stream, _, token) =>
        {
            if (await Wire.ReadAsync(stream, Wire.MaxClientPayload, token) is not { } hello) return;
            hellos.Writer.TryWrite(hello);
            var catalog = new RemoteCatalog("HDR Test", [], false, 1, Wire.Decode<JsonElement>("{\"desktop\":{}}"u8));
            await Wire.WriteAsync(stream, MessageKind.WindowList, Wire.Encode(catalog), token);
            if (Wire.Decode<DeviceHello>(hello.Payload)?.SupportsHlg != true)
            {
                // The viewer sends FetchMenu after receiving the catalog. Closing with that
                // request unread can reset the socket before the viewer gets Goodbye.
                if (await Wire.ReadAsync(stream, Wire.MaxClientPayload, token) is not { Kind: MessageKind.FetchMenu }) return;
                await Wire.WriteAsync(stream, MessageKind.Goodbye, Wire.Encode(new { }), token);
                return;
            }
            await Wire.WriteAsync(stream, MessageKind.ParameterSets, hdr.ParameterSets!, token);
            await Wire.WriteAsync(stream, MessageKind.ParameterSets, hdr.ParameterSets!, token);
            while (await Wire.ReadAsync(stream, Wire.MaxClientPayload, token) is { } message)
            {
                if (message.Kind != MessageKind.KeyframeRequest) continue;
                requests.Writer.TryWrite(message);
                for (int i = 0; i < 2; i++)
                    await Wire.WriteAsync(stream, MessageKind.Frame, new byte[] { 0, 0, 0, 99, 0 }, token, keyframe: true);
            }
        });
        server.SetRequirePairing(false);
        await server.StartAsync(0, ct, loopbackOnly: true);
        var client = new ViewerClient(viewer, Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), ffmpeg);
        Task ConnectAsync(bool hdrReady) => client.ViewAsync("127.0.0.1", server.Port,
            Channel.CreateUnbounded<WireMessage>().Reader, _ => { }, frame => frame.Dispose(), ct,
            callbacks: new ViewerCallbacks(Goodbye: _ => receivedGoodbye = true),
            hdrSurfaceReady: hdrReady, videoOptions: new(HardwareAcceleration: false));
        try
        {
            await ConnectAsync(true);
            throw new InvalidOperationException("The viewer accepted persistent corrupt HLG keyframes.");
        }
        catch (ViewerHdrDecodeException) { }
        Check(hellos.Reader.TryRead(out var offer) && offer is { Kind: MessageKind.Hello, IsKeyframe: false, Timestamp: > 0 } &&
            Wire.Decode<DeviceHello>(offer.Payload) is { Protocol: 1, SupportsHlg: true },
            "an unmarked host receives a timestamped HLG Hello first on an eligible connection");
        Check(requests.Reader.TryRead(out var request) && request.Payload.Length == 0, "missing keyframe sends an empty request");
        await ConnectAsync(false);
        Check(receivedGoodbye, "the SDR fallback session receives the host's Goodbye before closing");
        Check(hellos.Reader.TryRead(out var fallback) && fallback.Kind == MessageKind.Hello &&
            !Wire.Decode<JsonElement>(fallback.Payload).TryGetProperty("videoHDR", out _), "SDR reconnect omits videoHDR");
    }

    private static void RunShader()
    {
        D3D11.D3D11CreateDevice(null, DriverType.Warp, DeviceCreationFlags.None, [FeatureLevel.Level_11_0],
            out var device, out _, out var context).CheckError();
        using var graphics = device!;
        using var draw = context!;
        using var vertex = graphics.CreateVertexShader(Compiler.Compile(HdrViewerSurface.Shader, "Vertex", "HLG", "vs_5_0").Span);
        using var pixel = graphics.CreatePixelShader(Compiler.Compile(HdrViewerSurface.Shader, "Pixel", "HLG", "ps_5_0").Span);
        using var sampler = graphics.CreateSamplerState(SamplerDescription.LinearClamp);
        using var constants = graphics.CreateBuffer(32, BindFlags.ConstantBuffer);
        using var luma = graphics.CreateTexture2D(new(Format.R16_UNorm, 2, 2, 1, 1, BindFlags.ShaderResource));
        using var chroma = graphics.CreateTexture2D(new(Format.R16G16_UNorm, 1, 1, 1, 1, BindFlags.ShaderResource));
        using var lumaView = graphics.CreateShaderResourceView(luma);
        using var chromaView = graphics.CreateShaderResourceView(chroma);
        using var target = graphics.CreateTexture2D(new(Format.R16G16B16A16_Float, 2, 2, 1, 1, BindFlags.RenderTarget));
        using var targetView = graphics.CreateRenderTargetView(target);
        using var readback = graphics.CreateTexture2D(new(Format.R16G16B16A16_Float, 2, 2, 1, 1,
            BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read));
        draw.UpdateSubresource<ushort>(new ushort[] { 64 << 6, 721 << 6, 940 << 6, 940 << 6 }, luma, rowPitch: 4);
        draw.UpdateSubresource<ushort>(new ushort[] { 512 << 6, 512 << 6 }, chroma, rowPitch: 4);
        draw.OMSetRenderTargets(targetView);
        draw.RSSetViewport(new Vortice.Mathematics.Viewport(0, 0, 2, 2));
        draw.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        draw.VSSetShader(vertex);
        draw.PSSetShader(pixel);
        draw.PSSetShaderResource(0, lumaView);
        draw.PSSetShaderResource(1, chromaView);
        draw.PSSetSampler(0, sampler);
        draw.PSSetConstantBuffer(0, constants);

        var hdr = Draw(1);
        var sdr = Draw(0);
        byte[] recovered = new byte[16];
        HlgSdrBitmap.Convert(MemoryMarshal.AsBytes<ushort>(new ushort[] { 64 << 6, 721 << 6, 940 << 6, 940 << 6,
            512 << 6, 512 << 6 }).ToArray(), new(2, 2, 0), recovered, CancellationToken.None);
        static byte SrgbFromLinear(float linear) => (byte)Math.Round(255 * (linear <= .0031308f ? 12.92f * linear :
            1.055f * Math.Pow(linear, 1 / 2.4f) - .055f));
        Check(recovered[0] == 0 && Math.Abs(recovered[4] - SrgbFromLinear(sdr.Diffuse)) <= 1 &&
            Math.Abs(recovered[8] - SrgbFromLinear(sdr.Peak)) <= 1 && recovered[15] == 255,
            "software HDR recovery matches GPU tone mapping for black, diffuse white and the highlight");
        Check(Math.Abs(hdr.Black) < .001f && Math.Abs(hdr.Diffuse - 203 / 80f) < .02f &&
            Math.Abs(hdr.Peak - 12.5f) < .02f && sdr.Black == 0 && sdr.Diffuse is > .45f and < .6f
            && sdr.Peak is > .9f and <= 1, "shader preserves HLG highlights in scRGB and maps them for SDR");
        var adapted = Draw(1, 600);
        Check(Math.Abs(adapted.Black) < .001f && Math.Abs(adapted.Peak - 600 / 80f) < .02f &&
            Math.Abs(adapted.Diffuse - 1.7244f) < .03f,
            "HLG system gamma and peak adapt to a 600-nit display");
        var lowPeak = Draw(1, 80);
        Check(float.IsFinite(lowPeak.Black) && Math.Abs(lowPeak.Black) < .001f && Math.Abs(lowPeak.Peak - 1) < .005f,
            "low display luminance preserves finite black with HLG system gamma below one");
        var centeredCrop = Draw(1, horizontalSpan: .5f);
        var leadingCrop = Draw(1, horizontalSpan: .5f, alignLeading: true);
        Check(centeredCrop.Black > .05f && Math.Abs(leadingCrop.Black) < .001f,
            "HDR seamless crop preserves the leading edge while centered fill crops both sides");

        // Limited-range BT.2020 red at HLG signal level 1, using rounded 10-bit YCbCr codes.
        draw.UpdateSubresource<ushort>(new ushort[] { 294 << 6, 294 << 6, 294 << 6, 294 << 6 }, luma, rowPitch: 4);
        draw.UpdateSubresource<ushort>(new ushort[] { 387 << 6, 960 << 6 }, chroma, rowPitch: 4);
        Draw(1);
        var red = ReadRgb();
        Check(Math.Abs(red.R - 15.8720f) < .03f && Math.Abs(red.G + 1.1905f) < .01f && Math.Abs(red.B + .1735f) < .005f,
            "HLG BT.2020 red preserves scRGB gamut and highlight energy");
        Draw(0);
        var mappedRed = ReadRgb();
        HlgSdrBitmap.Convert(MemoryMarshal.AsBytes<ushort>(new ushort[] { 294 << 6, 294 << 6, 294 << 6, 294 << 6,
            387 << 6, 960 << 6 }).ToArray(), new(2, 2, 0), recovered, CancellationToken.None);
        Check(Math.Abs(recovered[2] - SrgbFromLinear(mappedRed.R)) <= 1 && recovered[1] <= 1 && recovered[0] <= 1,
            "software HDR recovery matches GPU gamut mapping for saturated red");
        Check(mappedRed.R is > .99f and <= 1 && mappedRed.G is >= 0 and < .001f && mappedRed.B is >= 0 and < .001f,
            "SDR conversion keeps saturated red within the display gamut");

        draw.UpdateSubresource<ushort>(new ushort[] { 64 << 6, 502 << 6, 503 << 6, 940 << 6 }, luma, rowPitch: 4);
        draw.UpdateSubresource<ushort>(new ushort[] { 512 << 6, 512 << 6 }, chroma, rowPitch: 4);
        var tenBitSdr = Draw(0, encoding: 2);
        Check(tenBitSdr.Black == 0 && Math.Abs(tenBitSdr.Diffuse - Rgb16VideoFormat.ToLinear(.5)) < .001 &&
            tenBitSdr.Peak > tenBitSdr.Diffuse && Draw(1, 600, encoding: 2) == tenBitSdr,
            "native SDR P010 preserves adjacent 10-bit levels on SDR and HDR outputs");
        // Limited-range Rec.709 red. Both presentation paths must use the SDR transfer and matrix.
        draw.UpdateSubresource<ushort>(new ushort[] { 250 << 6, 250 << 6, 250 << 6, 250 << 6 }, luma, rowPitch: 4);
        draw.UpdateSubresource<ushort>(new ushort[] { 409 << 6, 960 << 6 }, chroma, rowPitch: 4);
        Draw(1, encoding: 2);
        var sdrRed = ReadRgb();
        var sdrFormat = new Sdr10VideoFormat(2, 2, 0);
        sdrFormat.ConvertToBgra(MemoryMarshal.AsBytes<ushort>(new ushort[] { 250 << 6, 250 << 6, 250 << 6, 250 << 6,
            409 << 6, 960 << 6 }).ToArray(), recovered, CancellationToken.None);
        Check(sdrRed.R > .995f && sdrRed.G < .002f && sdrRed.B < .002f &&
            Math.Abs(recovered[2] - SrgbFromLinear(sdrRed.R)) <= 1 && recovered[0] < 2 && recovered[1] < 2,
            "native SDR P010 and the software fallback show BT.709 primaries without HDR tone mapping");

        (float R, float G, float B) ReadRgb()
        {
            var mapped = draw.Map(readback, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                return (Read(0), Read(2), Read(4));
                float Read(int offset) => (float)BitConverter.UInt16BitsToHalf((ushort)Marshal.ReadInt16(mapped.DataPointer, offset));
            }
            finally { draw.Unmap(readback, 0); }
        }

        (float Black, float Diffuse, float Peak) Draw(float hdrDisplay, float peakNits = 1000,
            float horizontalSpan = 1, bool alignLeading = false, int encoding = 0)
        {
            draw.UpdateSubresource<float>(new[] { 0, 0, horizontalSpan, 1, hdrDisplay, peakNits, alignLeading ? 1 : 0, encoding }, constants);
            draw.Draw(3, 0);
            draw.CopyResource(readback, target);
            var mapped = draw.Map(readback, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try { return (Read(0), Read(8), Read((int)mapped.RowPitch)); }
            finally { draw.Unmap(readback, 0); }

            float Read(int offset) => (float)BitConverter.UInt16BitsToHalf((ushort)Marshal.ReadInt16(mapped.DataPointer, offset));
        }
    }

    private static async Task CheckTenBitGradientAsync(string ffmpeg, CancellationToken ct)
    {
        var packets = await EncodeAsync(ffmpeg, true, ct, gradient: true);
        var configuration = HevcConfiguration.Parse(packets[0].ParameterSets!)!;
        Check(configuration.Hlg is { Width: 1024, Height: 16 }, "lossless gradient carries the expected Main 10 HLG format");
        byte[]? reference = null;
        foreach (bool automatic in new[] { false, true })
        {
            var firstRow = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var decoder = new HevcViewerDecoder(ffmpeg, frame =>
            {
                using (frame) firstRow.TrySetResult(frame.Data.AsSpan(0, 1024 * 16 * 3).ToArray());
            }, ct, configuration.Hlg, hardwareAcceleration: automatic);
            await decoder.WriteAsync(configuration.AnnexB, ct, endOfFrame: false);
            foreach (var packet in packets)
            {
                Check(configuration.TryReadFrame((byte[])packet.Payload.Clone(), packet.IsKeyframe, out var annexB),
                    "gradient frame has valid NAL units");
                await decoder.WriteAsync(annexB, ct);
            }
            decoder.CompleteInput();
            byte[] decodedPixels = await firstRow.Task.WaitAsync(ct);
            SdrPrecisionTests.DrawAndCheck(decodedPixels, 1024, 16, hlg: true);
            byte[] pixels = decodedPixels[..2048];
            var codes = new HashSet<ushort>();
            for (int i = 0; i < pixels.Length; i += 2)
                codes.Add((ushort)(System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(pixels.AsSpan(i)) >> 6));
            Check(codes.Count > 700, "Main 10 decode retains more than eight-bit luminance precision");
            if (reference is null) reference = pixels;
            else Check(pixels.SequenceEqual(reference), "automatic and software HLG decoding preserve identical lossless ten-bit samples");
        }
    }

    private static async Task<EncodedVideoFrame[]> EncodeAsync(string ffmpeg, bool hdr, CancellationToken ct, string? transfer = null,
        bool gradient = false)
    {
        var start = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        var output = hdr ? "yuv420p10le" : "yuv420p";
        var color = hdr || transfer is not null
            ? $":colorprim=bt2020:transfer={transfer ?? "arib-std-b67"}:colormatrix=bt2020nc:range=limited" : "";
        string source = gradient ? "nullsrc=size=1024x16,format=yuv420p10le,geq=lum='64+876*X/(W-1)':cb=512:cr=512"
            : "testsrc2=size=128x72:rate=30";
        string[] args = ["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", source,
            "-frames:v", gradient ? "1" : "20", "-pix_fmt", output, "-c:v", "libx265", "-preset", "ultrafast", "-tune", "zerolatency",
            "-x265-params", $"info=0:repeat-headers=1:aud=1:pools=none:frame-threads=1:log-level=error:keyint=10{color}{(gradient ? ":lossless=1" : "")}",
            "-f", "hevc", "pipe:1"];
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Could not start test video encoder.");
        using var bytes = new MemoryStream();
        var errors = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.StandardOutput.BaseStream.CopyToAsync(bytes, ct);
            await process.WaitForExitAsync(ct);
            Check(process.ExitCode == 0, await errors);
            return ParsePackets(bytes.ToArray());
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    private static EncodedVideoFrame[] ParsePackets(byte[] bytes)
    {
        var parser = new HevcAnnexBReader();
        var packets = new List<EncodedVideoFrame>();
        parser.Append(bytes, Add);
        parser.Complete(Add);
        return [.. packets];

        void Add(byte[] payload, bool keyframe, byte[]? config) => packets.Add(new(payload, keyframe, 1, config));
    }
}
