using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sill.Windows.Host;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Video;
using Sill.Windows.Viewer;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace Sill.Windows.UiTests;

public sealed partial class TestApplication
{
    // Explicit host-desktop review. Only generated windows owned by this process are captured.
    private static async Task CheckNativeHdrViewerAsync(string state, string ffmpeg, bool automatic)
    {
        const int width = 640, height = 360;
        var output = new Sill.Windows.Desktop.DesktopCatalog().Displays().FirstOrDefault(display =>
            HdrViewerSurface.GetMonitorInfo(display.Handle).Enabled && display.Bounds.Width >= 960 && display.Bounds.Height >= 700);
        if (output is null || !GraphicsCaptureWorker.IsSupported)
        {
            Console.WriteLine("SKIP native HDR viewer: an active HDR output of at least 960 by 700 pixels and Windows Graphics Capture are required. Display settings remain unchanged.");
            return;
        }
        nint foreground = NativeHdrGetForegroundWindow();
        var ready = new TaskCompletionSource<NativeHdrSource>(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? sourceError = null;
        var thread = new Thread(() =>
        {
            try
            {
                System.Windows.Forms.Application.SetUnhandledExceptionMode(System.Windows.Forms.UnhandledExceptionMode.ThrowException, true);
                using var source = new NativeHdrSource { ShowInTaskbar = false,
                    FormBorderStyle = System.Windows.Forms.FormBorderStyle.None,
                    StartPosition = System.Windows.Forms.FormStartPosition.Manual,
                    Bounds = new(output.Bounds.Left + 16, output.Bounds.Top + 16, width, height) };
                source.Shown += (_, _) => ready.TrySetResult(source);
                System.Windows.Forms.Application.Run(source);
            }
            catch (Exception error) { sourceError = error; ready.TrySetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var fixture = await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            using var hostIdentity = HostIdentity.CreateEphemeral();
            using var viewerIdentity = HostIdentity.CreateEphemeral();
            using var pairing = new PairingManager(hostIdentity, null, "HDR viewer fixture");
            int port = 0;
            await using var host = StreamHost.CreateWindowVideoFixture("HDR viewer fixture", ffmpeg,
                () => hostIdentity.CreateSignedHostInfo("HDR viewer fixture", port),
                new(CaptureTargetKind.Window, fixture.Handle, (uint)Environment.ProcessId));
            host.SetHardwareEncoding(automatic);
            await using var server = new LanServer(hostIdentity, pairing, (stream, _, ct) => host.RunSessionAsync(stream, ct));
            await server.StartAsync(0, timeout.Token, loopbackOnly: true);
            port = server.Port;
            host.Start();
            var client = new ViewerClient(viewerIdentity, Path.Combine(state, "native-host.dpapi"), ffmpeg);
            await client.PairAsync("127.0.0.1", port, pairing.OpenPairingWindow(port).Code, timeout.Token);
            new ViewerPreferences(ControlHost: false, MuteAudio: true,
                Media: new(HardwareDecoding: automatic)).Save(Path.Combine(state, "preferences.dpapi"));
            var viewer = new ViewerWindow(client, false, state, appPreferences: new(state));
            Task? session = null;
            try
            {
                nint handle = WinRT.Interop.WindowNative.GetWindowHandle(viewer);
                NativeHdrSetWindowLongPtr(handle, -20, NativeHdrGetWindowLongPtr(handle, -20) | 0x08000000); // WS_EX_NOACTIVATE
                Require((NativeHdrGetWindowLongPtr(handle, -20) & 0x08000000) != 0,
                    "native viewer must prohibit window activation before it is shown");
                viewer.AppWindow.MoveAndResize(new(output.Bounds.Left + 20, output.Bounds.Top + 20, 920, 650));
                viewer.AppWindow.Show(false);
                await UntilAsync(() => ((FrameworkElement)viewer.Content).IsLoaded, "nonactivating native viewer");
                GetPrivateField<TextBox>(viewer, "address").Text = "127.0.0.1";
                GetPrivateField<NumberBox>(viewer, "port").Value = port;
                GetPrivateField<ToggleSwitch>(viewer, "requestHdr").IsOn = true;
                session = (Task)typeof(ViewerWindow).GetMethod("StartSessionAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(viewer, null)!;
                SetPrivateField(viewer, "activeSession", session);
                var sources = GetPrivateField<ComboBox>(viewer, "sources");
                await UntilAsync(() => sources.IsEnabled && sources.Items.Count >= 3, "native viewer catalog");
                sources.SelectedIndex = 2;
                var panel = GetPrivateField<SwapChainPanel>(viewer, "hdrPanel");
                await UntilAsync(() => panel.Visibility == Visibility.Visible && GetPrivateField<long>(viewer, "presentedFrames") >= 3,
                    "native HDR swap-chain presentation");
                Require(host.State.Stream is { Hdr: true, BitDepth: 10, Codec: "HEVC" }, "production host must send Main 10 HLG");
                if (!automatic)
                    Require(host.State.Stream?.Encoder == "libx265" && GetPrivateField<string>(viewer, "videoDecodeMode").StartsWith("Software", StringComparison.Ordinal),
                        "disabling acceleration must use software encoding and decoding");
                Require(HdrViewerSurface.GetDisplayInfo(handle).Enabled && GetPrivateField<bool>(viewer, "hdrDisplayEnabled"),
                    "actual viewer output must report HDR");
                var presenter = GetPrivateField<HdrViewerSurface>(viewer, "hdrSurface");
                var chain = GetPrivateField<IDXGISwapChain3>(presenter, "swapChain");
                Require(chain.Description1.Format == Format.R16G16B16A16_Float &&
                    chain.CheckColorSpaceSupport(ColorSpaceType.RgbFullG10NoneP709).HasFlag(SwapChainColorSpaceSupportFlags.Present),
                    "actual viewer must use an FP16 swap chain with scRGB presentation support");
                var root = (FrameworkElement)viewer.Content;
                var panelOrigin = panel.TransformToVisual(root).TransformPoint(new(0, 0));
                double scale = root.XamlRoot.RasterizationScale;
                var clientOrigin = new NativeHdrPoint();
                Require(NativeHdrClientToScreen(handle, ref clientOrigin), "viewer client position must be available");
                Marshal.ThrowExceptionForHR(NativeHdrDwmGetWindowAttribute(handle, 9, out var capturedBounds, Marshal.SizeOf<NativeHdrRect>()));
                var samples = new (int X, int Y)[8];
                for (int column = 0; column < samples.Length; column++)
                    samples[column] = ((int)Math.Round(clientOrigin.X - capturedBounds.Left + (panelOrigin.X + panel.ActualWidth * (column + .5) / 8) * scale),
                        (int)Math.Round(clientOrigin.Y - capturedBounds.Top + (panelOrigin.Y + panel.ActualHeight * .5) * scale));
                float[] pixels = await ReadNativeViewerAsync(handle, samples, timeout.Token);
                float peak = GetPrivateField<float>(viewer, "hdrPeakNits");
                float highlight = pixels[9] * 80, diffuse = pixels[6] * 80;
                Console.WriteLine($"Native ViewerWindow WGC readback: diffuse {diffuse:F0} cd/m2; highlight {highlight:F0} cd/m2; reported output peak {peak:F0} cd/m2; {host.State.Stream!.Encoder}; {GetPrivateField<string>(viewer, "videoDecodeMode")}; FP16 scRGB.");
                Require(highlight > diffuse * 3 && highlight > 350 && Math.Abs(highlight - peak) < peak * .18f,
                    "presented HDR highlight must exceed diffuse white and track the reported output peak");
                double gamma = peak is >= 400 and <= 2000 ? 1.2 + .42 * Math.Log10(peak / 1000) :
                    1.2 * Math.Pow(1.111, Math.Log2(peak / 1000));
                double expectedDiffuse = peak * Math.Pow(.203, gamma / 1.2);
                Require(Math.Abs(diffuse - expectedDiffuse) < expectedDiffuse * .13 + 5,
                    "presented diffuse white must follow HLG adaptation to the actual output peak");
                Require(pixels.Take(3).All(value => Math.Abs(value) < .04f), "presented HDR black must remain black");
                for (int color = 0; color < 3; color++)
                {
                    float intended = pixels[(4 + color) * 3 + color];
                    Require(intended > .2f && Enumerable.Range(0, 3).Where(channel => channel != color)
                        .All(channel => Math.Abs(pixels[(4 + color) * 3 + channel]) < intended * .18f + .025f),
                        "presented HDR primaries must retain their channels");
                }
                Require(NativeHdrGetForegroundWindow() == foreground, "native HDR fixture must preserve foreground focus");
                Console.WriteLine("PASS generated FP16 source, real WGC host capture, pinned TLS, normal ViewerWindow source selection and decode, physical HDR output scRGB presentation, and FP16 capture of only the viewer window.");
                Console.WriteLine("SKIP photometric calibration: WGC verifies compositor pixels, while physical panel luminance requires a meter.");
            }
            finally
            {
                InvokePrivate(viewer, "CancelSession");
                if (session is not null) await session.WaitAsync(TimeSpan.FromSeconds(10));
                viewer.Close();
            }
        }
        finally
        {
            if (!fixture.IsDisposed) fixture.BeginInvoke(() => fixture.Close());
            Require(thread.Join(TimeSpan.FromSeconds(10)), "native HDR source must close");
            if (sourceError is not null) throw sourceError;
        }
        static void Require(bool condition, string reason)
        {
            if (!condition) throw new InvalidOperationException(reason);
        }
    }

    private static async Task<float[]> ReadNativeViewerAsync(nint window, (int X, int Y)[] samples, CancellationToken ct)
    {
        NativeHdrGetWindowThreadProcessId(window, out uint owner);
        if (owner != Environment.ProcessId) throw new InvalidOperationException("Viewer capture requires a process-owned fixture window.");
        var item = GraphicsCaptureWorker.CreateItem(new(CaptureTargetKind.Window, window, owner));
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
        using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(captureDevice, DirectXPixelFormat.R16G16B16A16Float, 2, item.Size);
        using var capture = pool.CreateCaptureSession(item);
        capture.IsCursorCaptureEnabled = false;
        capture.StartCapture();
        await Task.Delay(250, ct);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            using var frame = pool.TryGetNextFrame();
            if (frame is null) { await Task.Delay(30, ct); continue; }
            // Use the production interop accessor without adding a public capture API for tests.
            using var texture = (ID3D11Texture2D)typeof(GraphicsCaptureWorker).GetMethod("GetTexture",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.Invoke(null, [frame.Surface])!;
            var description = texture.Description;
            description.Usage = ResourceUsage.Staging;
            description.BindFlags = BindFlags.None;
            description.CPUAccessFlags = CpuAccessFlags.Read;
            description.MiscFlags = ResourceOptionFlags.None;
            using var staging = graphics.CreateTexture2D(description);
            draw.CopyResource(staging, texture);
            var mapped = draw.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                var result = new float[samples.Length * 3];
                for (int index = 0; index < samples.Length; index++)
                {
                    var sample = samples[index];
                    if (sample.X < 0 || sample.Y < 0 || sample.X >= frame.ContentSize.Width || sample.Y >= frame.ContentSize.Height)
                        throw new InvalidOperationException("Viewer sample lies outside the captured fixture.");
                    for (int component = 0; component < 3; component++)
                        result[index * 3 + component] = (float)BitConverter.UInt16BitsToHalf((ushort)Marshal.ReadInt16(mapped.DataPointer,
                            sample.Y * (int)mapped.RowPitch + sample.X * 8 + component * 2));
                }
                return result;
            }
            finally { draw.Unmap(staging, 0); }
        }
    }

    private sealed class NativeHdrSource : System.Windows.Forms.Form
    {
        private ID3D11Device? device;
        private ID3D11DeviceContext? context;
        private IDXGISwapChain3? chain;
        private ID3D11Texture2D? picture;
        private readonly System.Windows.Forms.Timer timer = new() { Interval = 30 };
        protected override bool ShowWithoutActivation => true;
        protected override System.Windows.Forms.CreateParams CreateParams
        {
            get { var value = base.CreateParams; value.ExStyle |= 0x08000000; return value; }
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
                Width = 640, Height = 360, Format = Format.R16G16B16A16_Float,
                SampleDescription = new(1, 0), BufferUsage = Usage.RenderTargetOutput,
                BufferCount = 2, Scaling = Scaling.Stretch, SwapEffect = SwapEffect.FlipSequential, AlphaMode = AlphaMode.Ignore
            });
            chain = created.QueryInterface<IDXGISwapChain3>();
            chain.SetColorSpace1(ColorSpaceType.RgbFullG10NoneP709);
            picture = device.CreateTexture2D(new(Format.R16G16B16A16_Float, 640, 360, 1, 1, BindFlags.None));
            var linear = new Half[640 * 360 * 4];
            for (int y = 0; y < 360; y++)
                for (int x = 0; x < 640; x++)
                {
                    int column = x / 80, offset = (y * 640 + x) * 4;
                    for (int color = 0; color < 3; color++) linear[offset + color] = (Half)(column switch
                    { 0 => 0, 1 => 1, 2 => 203f / 80, 3 => 12.5f, 4 or 5 or 6 => color == column - 4 ? 1 : 0, _ => .5f });
                    linear[offset + 3] = (Half)1;
                }
            context!.UpdateSubresource<Half>(linear, picture, rowPitch: 640 * 8);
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
            if (disposing) { timer.Dispose(); picture?.Dispose(); chain?.Dispose(); context?.Dispose(); device?.Dispose(); }
            base.Dispose(disposing);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeHdrPoint { internal int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeHdrRect { internal int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")] private static extern nint NativeHdrGetForegroundWindow();
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint NativeHdrGetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint NativeHdrSetWindowLongPtr(nint window, int index, nint value);
    [DllImport("user32.dll", EntryPoint = "ClientToScreen")] private static extern bool NativeHdrClientToScreen(nint window, ref NativeHdrPoint point);
    [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")] private static extern uint NativeHdrGetWindowThreadProcessId(nint window, out uint owner);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] private static extern int NativeHdrDwmGetWindowAttribute(nint window, int attribute, out NativeHdrRect value, int size);
    [DllImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice")] private static extern int NativeHdrCreateDevice(nint device, out nint result);
}
