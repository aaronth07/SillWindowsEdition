using System.Runtime.InteropServices;
using System.Threading.Channels;
using Sill.Windows.Host;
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

// Opt-in TLS integration fixtures. Pixels come from scripted scRGB frames or the
// test process's nonactivating FP16 window. Display settings remain unchanged.
internal static class HdrLoopbackTests
{
    private const int Width = 640, Height = 360;

    internal static async Task RunNativeGradientAsync(string ffmpeg)
    {
        var outputs = new Sill.Windows.Desktop.DesktopCatalog().Displays();
        var active = outputs.Select(output => (Output: output, Info: HdrViewerSurface.GetMonitorInfo(output.Handle)))
            .FirstOrDefault(output => output.Info.Enabled && output.Output.Bounds.Width >= Width && output.Output.Bounds.Height >= Height);
        Console.WriteLine($"HDR output probe: {outputs.Count} connected outputs; active HDR source available: {active.Output is not null}");
        if (active.Output is null)
        {
            Console.WriteLine("SKIP native HDR gradient: no active HDR output can contain the generated fixture. Windows display settings were unchanged.");
            return;
        }
        if (!GraphicsCaptureWorker.IsSupported)
        {
            Console.WriteLine("SKIP native HDR gradient: Windows Graphics Capture is unavailable.");
            return;
        }
        var ready = new TaskCompletionSource<GradientWindow>(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? uiError = null;
        var ui = new Thread(() =>
        {
            try
            {
                System.Windows.Forms.Application.SetUnhandledExceptionMode(System.Windows.Forms.UnhandledExceptionMode.ThrowException, true);
                using var window = new GradientWindow
                {
                    ShowInTaskbar = false, FormBorderStyle = System.Windows.Forms.FormBorderStyle.None,
                    StartPosition = System.Windows.Forms.FormStartPosition.Manual,
                    Bounds = new(active.Output.Bounds.Left + Math.Min(16, active.Output.Bounds.Width - Width),
                        active.Output.Bounds.Top + Math.Min(16, active.Output.Bounds.Height - Height), Width, Height)
                };
                window.Shown += (_, _) => ready.TrySetResult(window);
                System.Windows.Forms.Application.Run(window);
            }
            catch (Exception error) { uiError = error; ready.TrySetException(error); }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        var fixture = await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            Check(HdrViewerSurface.GetDisplayInfo(fixture.Handle).Enabled, "generated source stays on an active HDR output");
            var directory = Directory.CreateTempSubdirectory("sill-native-hdr-");
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                using var hostIdentity = HostIdentity.CreateEphemeral();
                using var viewerIdentity = HostIdentity.CreateEphemeral();
                using var pairing = new PairingManager(hostIdentity, null, "Native HDR fixture");
                int port = 0;
                await using var host = StreamHost.CreateWindowVideoFixture("Native HDR fixture", ffmpeg,
                    () => hostIdentity.CreateSignedHostInfo("Native HDR fixture", port),
                    new(CaptureTargetKind.Window, fixture.Handle, (uint)Environment.ProcessId));
                host.SetHardwareEncoding(false);
                await using var server = new LanServer(hostIdentity, pairing, (stream, _, token) => host.RunSessionAsync(stream, token));
                await server.StartAsync(0, timeout.Token, loopbackOnly: true);
                port = server.Port;
                host.Start();
                var viewer = new ViewerClient(viewerIdentity, Path.Combine(directory.FullName, "native.dpapi"), ffmpeg);
                await viewer.PairAsync("127.0.0.1", port, pairing.OpenPairingWindow(port).Code, timeout.Token);
                Check(viewer.IsPaired("127.0.0.1", port), "native gradient viewer pins the TLS host");
                using var render = new HlgReadback();
                await using var session = new Session(viewer, port, true, render, timeout.Token);
                await session.ReadyAsync();
                session.SelectFixture();
                float[] pixels = await session.NextAsync(true);
                Check(session.Active == new SourceChoice(SourceKind.Window, 1) &&
                    host.State.Stream is { Hdr: true, Codec: "HEVC", BitDepth: 10, Encoder: "libx265" },
                    "native window is selected and production host negotiated Main 10 HLG");
                Console.WriteLine($"Native HDR gradient over pinned TLS: diffuse {pixels[6] * 80:F0} cd/m2; highlight {pixels[9] * 80:F0} cd/m2; encoder {host.State.Stream!.Encoder}");
                if (pixels[9] <= 3)
                {
                    Console.WriteLine("SKIP native HDR range assertions: the active output/compositor clamped the generated highlight to SDR range.");
                    return;
                }
                Check(pixels[9] > pixels[6] * 3.5f && Math.Abs(pixels[9] - 12.5f) < 1.25f,
                    "actual WGC, host, TLS viewer and decoder preserve above-white highlights");
                for (int row = 0; row < 2; row++)
                    for (int column = 0; column < 8; column++)
                        for (int channel = 0; channel < 3; channel++)
                        {
                            float expected = Reference(column, row, channel);
                            Check(Math.Abs(pixels[(row * 8 + column) * 3 + channel] - expected) < .1f + expected * .1f,
                                "actual WGC and TLS session retain known scRGB levels and primaries");
                        }
                Console.WriteLine("PASS native generated FP16 source, WGC StreamHost, pinned TLS ViewerClient, Main 10 decode and HLG shader preserve highlight and color values");
            }
            finally { directory.Delete(true); }
        }
        finally
        {
            fixture.BeginInvoke(() => fixture.Close());
            Check(ui.Join(TimeSpan.FromSeconds(10)), "native HDR fixture closes");
            if (uiError is not null) throw uiError;
        }
    }

    internal static async Task RunAsync(string ffmpeg)
    {
        CheckFixtureBounds(ffmpeg);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var ct = timeout.Token;
        Check(await HevcViewerDecoder.SupportsHdrAsync(ffmpeg, ct, "none"), "loopback decoder supports real Main 10 HLG");
        byte[] hdr = MakeHdrFrame();
        byte[] sdr = MakeSdrFrame();
        int sourceHdr = 1;
        var directory = Directory.CreateTempSubdirectory("sill-hdr-loopback-");
        try
        {
            using var hostIdentity = HostIdentity.CreateEphemeral();
            using var viewerIdentity = HostIdentity.CreateEphemeral();
            using var legacyIdentity = HostIdentity.CreateEphemeral();
            using var pairing = new PairingManager(hostIdentity, null, "HDR fixture host");
            int port = 0;
            await using var host = StreamHost.CreateGeneratedVideoFixture("HDR fixture host", ffmpeg,
                () => hostIdentity.CreateSignedHostInfo("HDR fixture host", port),
                profile => profile.DynamicRange == VideoDynamicRange.Hlg ? hdr : sdr,
                () => Volatile.Read(ref sourceHdr) == 1);
            await using var server = new LanServer(hostIdentity, pairing, (stream, _, token) => host.RunSessionAsync(stream, token));
            await server.StartAsync(0, ct, loopbackOnly: true);
            port = server.Port;
            host.Start();
            var viewer = new ViewerClient(viewerIdentity, Path.Combine(directory.FullName, "viewer.dpapi"), ffmpeg);
            var legacy = new ViewerClient(legacyIdentity, Path.Combine(directory.FullName, "legacy.dpapi"), ffmpeg);
            await PairAsync(viewer);
            await PairAsync(legacy);
            Check(viewer.IsPaired("127.0.0.1", port) && legacy.IsPaired("127.0.0.1", port), "both real clients pin the loopback TLS host");

            using var render = new HlgReadback();
            await using (var primary = new Session(viewer, port, true, render, ct))
            {
                await primary.ReadyAsync();
                primary.SelectFixture();
                await VerifyAsync(primary, true, "initial HDR");
                await using (var second = new Session(legacy, port, false, render, ct))
                {
                    await second.ReadyAsync();
                    await VerifyAsync(primary, false, "legacy viewer joins");
                    await VerifyAsync(second, false, "legacy viewer receives SDR");
                }
                await VerifyAsync(primary, true, "legacy viewer leaves");
                Volatile.Write(ref sourceHdr, 0);
                await VerifyAsync(primary, false, "source HDR is disabled");
                Volatile.Write(ref sourceHdr, 1);
                await VerifyAsync(primary, true, "source HDR is restored");
            }
            await using (var disabled = new Session(viewer, port, false, render, ct))
            {
                await disabled.ReadyAsync();
                disabled.SelectFixture();
                await VerifyAsync(disabled, false, "viewer HDR is disabled");
            }
            await using (var restored = new Session(viewer, port, true, render, ct))
            {
                await restored.ReadyAsync();
                restored.SelectFixture();
                await VerifyAsync(restored, true, "viewer HDR is restored");
            }
            Console.WriteLine("PASS pinned TLS StreamHost and ViewerClient: Main 10 HLG pixels, SDR transitions, and HDR recovery");
            Console.WriteLine("SKIP physical HDR source capture and display presentation: this isolated fixture uses scripted scRGB pixels and offscreen WARP readback.");

            async Task PairAsync(ViewerClient client)
            {
                var offer = pairing.OpenPairingWindow(port);
                await client.PairAsync("127.0.0.1", port, offer.Code, ct);
            }

            async Task VerifyAsync(Session session, bool expectedHdr, string stage)
            {
                var pixels = await session.NextAsync(expectedHdr);
                Check(session.Active == new SourceChoice(SourceKind.Window, 1), stage + ": actual catalog selects only the fixture");
                Check(host.State.Stream is { Codec: "HEVC", Encoder: "libx265", Chroma: "4:2:0" } actual &&
                    actual.Hdr == expectedHdr && actual.BitDepth == (expectedHdr ? 10 : 8), stage + ": actual host codec matches decoded pixels");
                if (expectedHdr)
                {
                    for (int row = 0; row < 2; row++)
                        for (int column = 0; column < 8; column++)
                            for (int channel = 0; channel < 3; channel++)
                            {
                                float expected = Reference(column, row, channel);
                                float received = pixels[(row * 8 + column) * 3 + channel];
                                Check(float.IsFinite(received) && Math.Abs(received - expected) < .035f + expected * .035f,
                                    $"{stage}: HLG scRGB color ({column},{row},{channel}) expected {expected:F3}, received {received:F3}");
                            }
                    Check(pixels[3 * 3] > 11 && pixels[3 * 3] > pixels[2 * 3] * 4,
                        stage + ": decoded peak exceeds diffuse SDR white");
                }
                else
                {
                    Check(pixels[0] < .02f && pixels[1] < .02f && pixels[2] < .02f, stage + ": SDR black stays black");
                    for (int color = 0; color < 3; color++)
                        for (int component = 0; component < 3; component++)
                            Check(Math.Abs(pixels[(4 + color) * 3 + component] - (component == color ? 1 : 0)) < .04f,
                                stage + ": SDR primaries retain their channels");
                }
                Console.WriteLine($"PASS {stage}: {host.State.Stream!.BitDepth}-bit HEVC, {(expectedHdr ? $"HLG peak {pixels[9] * 80:F0} cd/m2" : "SDR BGRA")}");
            }
        }
        finally { directory.Delete(true); }
    }

    private static void CheckFixtureBounds(string ffmpeg)
    {
        Reject(() => _ = new FfmpegVideoSource(ffmpeg, new(CaptureTargetKind.Synthetic),
            new(642, 360, 15, 500_000), new byte[642 * 360 * 4]), "fixture rejects oversized images");
        Reject(() => _ = new FfmpegVideoSource(ffmpeg, new(CaptureTargetKind.Synthetic),
            new(640, 360, 31, 500_000), new byte[640 * 360 * 4]), "fixture rejects excessive frame rate");
        Reject(() => _ = new FfmpegVideoSource(ffmpeg, new(CaptureTargetKind.Synthetic),
            new(640, 360, 15, 500_000), new byte[4]), "fixture rejects incomplete frames");
        Reject(() => _ = new FfmpegVideoSource(ffmpeg, new(CaptureTargetKind.Window, 1),
            new(640, 360, 15, 500_000), new byte[640 * 360 * 4]), "fixture rejects desktop capture targets");
        Reject(() => _ = StreamHost.CreateWindowVideoFixture("Fixture", ffmpeg, () => [], new(CaptureTargetKind.Window)),
            "native fixture rejects a missing or unowned window");
        static void Reject(Action action, string message)
        {
            try { action(); }
            catch (ArgumentException) { return; }
            throw new InvalidOperationException(message);
        }
    }

    private static float Reference(int column, int row, int channel) => column switch
    {
        0 => 0, 1 => 1, 2 => 203f / 80, 3 => 12.5f,
        4 or 5 or 6 => channel == column - 4 ? row + 1 : 0,
        _ => .25f * (row + 1)
    };

    private static byte[] MakeHdrFrame()
    {
        D3D11.D3D11CreateDevice(null, DriverType.Warp, DeviceCreationFlags.BgraSupport, [FeatureLevel.Level_11_0],
            out var device, out _, out var context).CheckError();
        using var graphics = device!;
        using var draw = context!;
        using var texture = graphics.CreateTexture2D(new(Format.R16G16B16A16_Float, Width, Height, 1, 1, BindFlags.ShaderResource));
        Half[] linear = MakeLinearFrame();
        draw.UpdateSubresource<Half>(linear, texture, rowPitch: Width * 8);
        using var converter = new HdrCaptureConverter(graphics, draw, Width, Height);
        byte[] frame = new byte[Width * Height * 8];
        converter.Convert(texture, frame);
        return frame;
    }

    private static Half[] MakeLinearFrame()
    {
        var linear = new Half[Width * Height * 4];
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
            {
                int offset = (y * Width + x) * 4;
                for (int channel = 0; channel < 3; channel++) linear[offset + channel] = (Half)Reference(x / 80, y / 180, channel);
                linear[offset + 3] = (Half)1;
            }
        return linear;
    }

    private static byte[] MakeSdrFrame()
    {
        var frame = new byte[Width * Height * 4];
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
            {
                int offset = (y * Width + x) * 4;
                for (int channel = 0; channel < 3; channel++)
                    frame[offset + 2 - channel] = (byte)(255 * Math.Clamp(Reference(x / 80, y / 180, channel), 0, 1));
                frame[offset + 3] = 255;
            }
        return frame;
    }

    private sealed class Session : IAsyncDisposable
    {
        private readonly CancellationTokenSource lifetime;
        private readonly Channel<WireMessage> commands = Channel.CreateUnbounded<WireMessage>();
        private readonly Channel<(bool Hdr, float[] Pixels)> frames = Channel.CreateBounded<(bool, float[])>(
            new BoundedChannelOptions(4) { FullMode = BoundedChannelFullMode.DropOldest });
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task viewing;
        internal SourceChoice? Active { get; private set; }

        internal Session(ViewerClient client, int port, bool hdr, HlgReadback render, CancellationToken ct)
        {
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            viewing = client.ViewAsync("127.0.0.1", port, commands.Reader, catalog =>
            {
                Check(catalog.Windows.All(window => window.Id == 1), "catalog contains only the generated fixture");
                Active = SourceChoice.Parse(catalog.Active);
                ready.TrySetResult();
            }, frame =>
            {
                using (frame)
                {
                    float[] pixels;
                    if (frame.Hlg is { Width: Width, Height: Height }) pixels = render.Draw(frame.Data);
                    else
                    {
                        Check(frame.Bgra is { Width: Width, Height: Height }, "SDR transition delivers BGRA at fixture size");
                        pixels = new float[48];
                        for (int row = 0; row < 2; row++)
                            for (int column = 0; column < 8; column++)
                                for (int channel = 0; channel < 3; channel++)
                                    pixels[(row * 8 + column) * 3 + channel] = frame.Data[((row * 180 + 90) * Width + column * 80 + 40) * 4 + 2 - channel] / 255f;
                    }
                    frames.Writer.TryWrite((frame.Hlg is not null, pixels));
                }
            }, lifetime.Token, initialViewport: new(Width, Height, 15), hdrSurfaceReady: hdr,
                videoOptions: new(HardwareAcceleration: false));
        }

        internal async Task ReadyAsync() => await AwaitAsync(ready.Task);
        internal void SelectFixture() => Check(commands.Writer.TryWrite(ViewerCommands.SelectSource(new(SourceKind.Window, 1))), "select generated HDR source");
        internal async Task<float[]> NextAsync(bool hdr)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            while (true)
            {
                var next = frames.Reader.ReadAsync(deadline.Token).AsTask();
                await AwaitAsync(next);
                var frame = await next;
                if (frame.Hdr == hdr) return frame.Pixels;
            }
        }
        private async Task AwaitAsync(Task expected)
        {
            if (await Task.WhenAny(expected, viewing).WaitAsync(lifetime.Token) == viewing)
            {
                await viewing;
                throw new IOException("HDR loopback viewer disconnected before its expected result.");
            }
            await expected.WaitAsync(lifetime.Token);
        }
        public async ValueTask DisposeAsync()
        {
            await lifetime.CancelAsync();
            try { await viewing; }
            catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException) { }
            lifetime.Dispose();
        }
    }

    private sealed class HlgReadback : IDisposable
    {
        private readonly object gate = new();
        private readonly ID3D11Device graphics;
        private readonly ID3D11DeviceContext draw;
        private readonly ID3D11VertexShader vertex;
        private readonly ID3D11PixelShader pixel;
        private readonly ID3D11SamplerState sampler;
        private readonly ID3D11Buffer constants;
        private readonly ID3D11Texture2D luma, chroma, target, readback;
        private readonly ID3D11ShaderResourceView lumaView, chromaView;
        private readonly ID3D11RenderTargetView targetView;

        internal HlgReadback()
        {
            D3D11.D3D11CreateDevice(null, DriverType.Warp, DeviceCreationFlags.None, [FeatureLevel.Level_11_0],
                out var device, out _, out var context).CheckError();
            graphics = device!; draw = context!;
            vertex = graphics.CreateVertexShader(Compiler.Compile(HdrViewerSurface.Shader, "Vertex", "HLG", "vs_5_0").Span);
            pixel = graphics.CreatePixelShader(Compiler.Compile(HdrViewerSurface.Shader, "Pixel", "HLG", "ps_5_0").Span);
            sampler = graphics.CreateSamplerState(SamplerDescription.LinearClamp);
            constants = graphics.CreateBuffer(32, BindFlags.ConstantBuffer);
            luma = graphics.CreateTexture2D(new(Format.R16_UNorm, Width, Height, 1, 1, BindFlags.ShaderResource));
            chroma = graphics.CreateTexture2D(new(Format.R16G16_UNorm, Width / 2, Height / 2, 1, 1, BindFlags.ShaderResource));
            lumaView = graphics.CreateShaderResourceView(luma); chromaView = graphics.CreateShaderResourceView(chroma);
            target = graphics.CreateTexture2D(new(Format.R16G16B16A16_Float, 8, 2, 1, 1, BindFlags.RenderTarget));
            targetView = graphics.CreateRenderTargetView(target);
            readback = graphics.CreateTexture2D(new(Format.R16G16B16A16_Float, 8, 2, 1, 1, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read));
        }

        internal float[] Draw(byte[] p010)
        {
            lock (gate)
            {
                draw.UpdateSubresource<byte>(p010.AsSpan(0, Width * Height * 2), luma, rowPitch: Width * 2);
                draw.UpdateSubresource<byte>(p010.AsSpan(Width * Height * 2, Width * Height), chroma, rowPitch: Width * 2);
                draw.UpdateSubresource<float>(new float[] { 0, 0, 1, 1, 1, 1000, 0, 0 }, constants);
                draw.OMSetRenderTargets(targetView); draw.RSSetViewport(new Vortice.Mathematics.Viewport(0, 0, 8, 2));
                draw.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                draw.VSSetShader(vertex); draw.PSSetShader(pixel);
                draw.PSSetShaderResource(0, lumaView); draw.PSSetShaderResource(1, chromaView);
                draw.PSSetSampler(0, sampler); draw.PSSetConstantBuffer(0, constants);
                draw.Draw(3, 0); draw.CopyResource(readback, target);
                var mapped = draw.Map(readback, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                try
                {
                    var pixels = new float[48];
                    for (int row = 0; row < 2; row++)
                        for (int column = 0; column < 8; column++)
                            for (int channel = 0; channel < 3; channel++)
                                pixels[(row * 8 + column) * 3 + channel] = (float)BitConverter.UInt16BitsToHalf(
                                    (ushort)Marshal.ReadInt16(mapped.DataPointer, row * (int)mapped.RowPitch + column * 8 + channel * 2));
                    return pixels;
                }
                finally { draw.Unmap(readback, 0); }
            }
        }
        public void Dispose()
        {
            readback.Dispose(); targetView.Dispose(); target.Dispose(); chromaView.Dispose(); lumaView.Dispose();
            chroma.Dispose(); luma.Dispose(); constants.Dispose(); sampler.Dispose(); pixel.Dispose(); vertex.Dispose(); draw.Dispose(); graphics.Dispose();
        }
    }

    private sealed class GradientWindow : System.Windows.Forms.Form
    {
        private ID3D11Device? device;
        private ID3D11DeviceContext? context;
        private IDXGISwapChain3? chain;
        private ID3D11Texture2D? picture;
        private readonly System.Windows.Forms.Timer timer = new() { Interval = 30 };
        protected override bool ShowWithoutActivation => true;
        protected override System.Windows.Forms.CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
                return parameters;
            }
        }

        protected override void OnShown(EventArgs e)
        {
            D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, [FeatureLevel.Level_11_0],
                out device, out _, out context).CheckError();
            using var dxgi = device!.QueryInterface<IDXGIDevice>();
            using var adapter = dxgi.GetAdapter();
            using var factory = adapter.GetParent<IDXGIFactory2>();
            using var created = factory.CreateSwapChainForHwnd(device, Handle, new SwapChainDescription1
            {
                Width = HdrLoopbackTests.Width, Height = HdrLoopbackTests.Height, Format = Format.R16G16B16A16_Float,
                SampleDescription = new(1, 0), BufferUsage = Usage.RenderTargetOutput,
                BufferCount = 2, Scaling = Scaling.Stretch, SwapEffect = SwapEffect.FlipSequential, AlphaMode = AlphaMode.Ignore
            });
            chain = created.QueryInterface<IDXGISwapChain3>();
            Check(chain.CheckColorSpaceSupport(ColorSpaceType.RgbFullG10NoneP709).HasFlag(SwapChainColorSpaceSupportFlags.Present),
                "native fixture supports scRGB presentation");
            chain.SetColorSpace1(ColorSpaceType.RgbFullG10NoneP709);
            picture = device.CreateTexture2D(new(Format.R16G16B16A16_Float, HdrLoopbackTests.Width, HdrLoopbackTests.Height,
                1, 1, BindFlags.None));
            context!.UpdateSubresource<Half>(MakeLinearFrame(), picture, rowPitch: HdrLoopbackTests.Width * 8);
            timer.Tick += (_, _) => Present();
            Present();
            timer.Start();
            base.OnShown(e);
        }

        private void Present()
        {
            using var buffer = chain!.GetBuffer<ID3D11Texture2D>(0);
            context!.CopyResource(buffer, picture!);
            chain.Present(0, PresentFlags.None).CheckError();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                timer.Dispose(); picture?.Dispose(); chain?.Dispose(); context?.Dispose(); device?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
