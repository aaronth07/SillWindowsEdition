using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SharpGen.Runtime;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Viewer;
using Vortice.Direct3D11;
using Vortice.DXGI;
using ResultCode = Vortice.DXGI.ResultCode;

namespace Sill.Windows.UiTests;

public sealed partial class TestApplication
{
    internal static bool PresentationRetries { get; set; }

    private static async Task CheckPresentationRetriesAsync(string state)
    {
        static void Require(bool condition, string reason)
        {
            if (!condition) throw new InvalidOperationException(reason);
        }
        foreach (var (name, customScaling, highPrecision) in new[]
        {
            ("scRGB", false, true), ("Direct2D SDR", true, false), ("Direct2D scRGB", true, true)
        })
        {
            string directory = Path.Combine(state, name.Replace(' ', '-'));
            Directory.CreateDirectory(directory);
            using var identity = HostIdentity.CreateEphemeral();
            using var session = new CancellationTokenSource();
            var viewer = new ViewerWindow(new ViewerClient(identity, Path.Combine(directory, "hosts.dpapi"), ""),
                false, directory, appPreferences: new(directory));
            SetPrivateField(viewer, "session", session);
            SetPrivateField(viewer, "outbound", Channel.CreateUnbounded<WireMessage>());
            SetPrivateField(viewer, "mediaPreferences", new ViewerMediaPreferences(Renderer: customScaling ? 2 : 0));
            GetPrivateField<RadioButtons>(viewer, "displayMode").SelectedIndex = 2;
            var source = new RemoteWindow(1, "Generated picture", "Fixture", Width: 16, Height: 8);
            var catalog = Catalog(new(SourceKind.Window, source.Id), [source]);
            ApplyCatalog(viewer, catalog);
            int submissions = 0;
            var observed = new List<float>();
            Result result = ResultCode.WasStillDrawing;
            SwapChainPresentation? presentation = null;
            long Presented() => GetPrivateField<long>(viewer, "presentedFrames");
            void Tick() => InvokePrivate(viewer, "PresentLatestFrame");
            void Feed(byte value, int width = 16, int height = 8, bool render = true)
            {
                int stride = highPrecision ? 8 : 4;
                byte[] pixels = ArrayPool<byte>.Shared.Rent(width * height * stride);
                for (int i = 0; i < width * height; i++)
                {
                    var pixel = pixels.AsSpan(i * stride, stride);
                    if (highPrecision)
                    {
                        for (int channel = 0; channel < 3; channel++)
                            BinaryPrimitives.WriteUInt16LittleEndian(pixel[(channel * 2)..], (ushort)(value * 257));
                        BinaryPrimitives.WriteUInt16LittleEndian(pixel[6..], ushort.MaxValue);
                    }
                    else { pixel.Fill(value); pixel[3] = 255; }
                }
                var frame = highPrecision ? new ViewerVideoFrame(pixels, rgb16: new(width, height)) :
                    new ViewerVideoFrame(pixels, bgra: new(width, height));
                InvokePrivate(viewer, "ReceiveVideoFrame", frame);
                if (render) Tick();
                Require(!GetPrivateField<bool>(viewer, "presenting"), $"{name}: synthetic frame must complete synchronously");
            }
            void Arm()
            {
                Feed(10);
                Require(!GetPrivateField<bool>(viewer, "scalingUnavailable"), $"{name}: graphics pipeline must initialize");
                var hdr = GetPrivateField<HdrViewerSurface?>(viewer, "hdrSurface");
                var scaler = GetPrivateField<Direct2DVideoScaler?>(viewer, "scaler");
                presentation = customScaling ? scaler?.Presentation : hdr?.Presentation;
                Require(presentation is not null, $"{name}: expected presenter must be available");
                presentation!.Submit = (chain, interval, flags) =>
                {
                    submissions++;
                    Require(interval == 0 && flags == PresentFlags.DoNotWait, $"{name}: retries must remain nonblocking");
                    var device = highPrecision ? GetPrivateField<ID3D11Device>(hdr!, "device") :
                        GetPrivateField<ID3D11Device>(scaler!, "sdrDevice");
                    observed.Add(ReadPreparedBlue(device, chain));
                    return result;
                };
            }
            void ExpectPixel(byte value)
            {
                float signal = value / 255f;
                float expected = highPrecision ? signal < .081f ? signal / 4.5f : MathF.Pow((signal + .099f) / 1.099f, 1 / .45f) : signal;
                Require(Math.Abs(observed[^1] - expected) < .003f, $"{name}: latest prepared output must contain pixel {value}");
            }
            try
            {
                Arm();
                long baseline = Presented();
                int before = submissions;
                Feed(32);
                long decoded = GetPrivateField<long>(viewer, "decodedFrames");
                Require(submissions == before + 1 && presentation!.IsPending && Presented() == baseline,
                    $"{name}: a busy submission must be retained and excluded from presentation FPS");
                for (int tick = 0; tick < 3; tick++) Tick();
                Require(submissions == before + 4 && Presented() == baseline && presentation!.IsPending,
                    $"{name}: an idle tick must attempt exactly one retry (submissions {submissions - before}, presented {Presented() - baseline}, pending {presentation!.IsPending}, locked {GetPrivateField<bool>(viewer, "locked")}, hdr {GetPrivateField<SwapChainPanel>(viewer, "hdrPanel").Visibility}, scaler {GetPrivateField<SwapChainPanel>(viewer, "scaledPicturePanel").Visibility}, reset {GetPrivateField<int>(viewer, "pictureResetPending")})");
                result = Result.Ok;
                Tick();
                ExpectPixel(32);
                Require(Presented() == baseline + 1 && !presentation!.IsPending &&
                    GetPrivateField<long>(viewer, "decodedFrames") == decoded && GetPrivateField<ViewerVideoFrame?>(viewer, "latestFrame") is null,
                    $"{name}: the retained picture must present once without decoding another frame");
                before = submissions;
                Tick();
                Require(submissions == before && Presented() == baseline + 1, $"{name}: success must retire the retry");

                result = ResultCode.WasStillDrawing;
                Feed(50);
                before = submissions;
                Feed(90, render: false);
                InvokePrivate(viewer, highPrecision ? "RedrawHdrPicture" : "DrawScaledSdr");
                Require(submissions == before, $"{name}: idle layout must defer to a newer queued frame");
                result = Result.Ok;
                Tick();
                ExpectPixel(90);
                Tick();
                Require(submissions == before + 1 && Presented() == baseline + 2 && !presentation!.IsPending,
                    $"{name}: a newer decoded frame must replace the refused output before any retry");

                result = ResultCode.WasStillDrawing;
                Feed(70);
                Feed(110, 24, 12);
                result = Result.Ok;
                Tick();
                ExpectPixel(110);
                Require(Presented() == baseline + 3 && !presentation!.IsPending,
                    $"{name}: format resize must retain only the newest prepared picture");

                result = ResultCode.WasStillDrawing;
                before = submissions;
                GetPrivateField<RadioButtons>(viewer, "displayMode").SelectedIndex = 0;
                Require(submissions == before + 1 && presentation!.IsPending,
                    $"{name}: an idle resize must prepare the retained picture at its new output size");
                result = Result.Ok;
                Tick();
                ExpectPixel(110);
                Require(Presented() == baseline + 3 && !presentation!.IsPending,
                    $"{name}: retrying a resize must keep the picture without counting the decoded frame twice");
                before = submissions;
                for (int layout = 0; layout < 3; layout++) InvokePrivate(viewer, "LayoutHdrPanel");
                Require(submissions == before, $"{name}: unchanged layout must avoid redundant redraws");
                GetPrivateField<RadioButtons>(viewer, "displayMode").SelectedIndex = 2;

                if (customScaling && !highPrecision)
                {
                    // A newer decode can arrive during the CPU copy of the frame being presented.
                    Feed(115, render: false);
                    before = submissions;
                    SetPrivateField(viewer, "presenting", true);
                    try { InvokePrivate(viewer, "DrawScaledSdr"); }
                    finally { SetPrivateField(viewer, "presenting", false); }
                    Require(submissions == before + 1, "Direct2D SDR: queued decodes must allow the in-progress upload to finish");
                    Tick();
                    baseline++;
                }

                result = ResultCode.WasStillDrawing;
                Feed(80);
                before = submissions;
                SetPrivateField(viewer, "latestCatalog", catalog with { Locked = true });
                Tick();
                result = Result.Ok;
                Tick();
                Require(submissions == before && !presentation!.IsPending && Presented() == baseline + 3,
                    $"{name}: a queued host lock must clear a refused output before the idle retry");
                ApplyCatalog(viewer, catalog);

                Arm();
                result = ResultCode.WasStillDrawing;
                Feed(95);
                before = submissions;
                SetPrivateField(viewer, "pictureResetPending", 1);
                result = Result.Ok;
                Tick();
                Require(submissions == before && !presentation!.IsPending,
                    $"{name}: a blank-picture reset must discard a refused output");

                Arm();
                result = ResultCode.WasStillDrawing;
                Feed(100);
                before = submissions;
                SetPrivateField(viewer, "latestCatalog", Catalog(new(SourceKind.Desktop), [source]));
                result = Result.Ok;
                Tick();
                Require(submissions == before && !presentation!.IsPending,
                    $"{name}: source changes must discard the previous source's refused output");

                Arm();
                result = ResultCode.WasStillDrawing;
                Feed(105);
                before = submissions;
                InvokePrivate(viewer, "ClearView");
                result = Result.Ok;
                Tick();
                Require(submissions == before && !presentation!.IsPending,
                    $"{name}: disconnect must discard a refused output");
                ApplyCatalog(viewer, catalog);

                Arm();
                result = ResultCode.WasStillDrawing;
                Feed(120);
                before = submissions;
                if (customScaling)
                {
                    result = ResultCode.DeviceRemoved;
                    Tick();
                    Require(submissions == before + 1 && !presentation!.IsPending &&
                        GetPrivateField<bool>(viewer, "scalingUnavailable") && !session.IsCancellationRequested,
                        $"{name}: a failed retry must discard the output and recover with automatic scaling");
                }
                else
                {
                    result = ResultCode.DeviceRemoved;
                    Tick();
                    Require(submissions == before + 1 && !presentation!.IsPending &&
                        GetPrivateField<HdrViewerSurface?>(viewer, "hdrSurface") is null && !session.IsCancellationRequested,
                        $"{name}: device removal must discard the pending presenter and keep the session usable");
                }
                before = submissions;
                Tick();
                Require(submissions == before, $"{name}: a failed device must never be retried");
                Require(!viewer.AppWindow.IsVisible, $"{name}: regression fixtures must keep the viewer hidden");

                SetPrivateField(viewer, "scalingUnavailable", false);
                SetPrivateField(viewer, "retryHdrPresenterAt", 0L);
                result = Result.Ok;
                Arm();
                result = ResultCode.WasStillDrawing;
                Feed(125);
                before = submissions;
                SetPrivateField(viewer, "closing", true);
                Tick();
                SetPrivateField(viewer, "closing", false);
                InvokePrivate(viewer, "CancelSession");
                Tick();
                Require(submissions == before, $"{name}: closing or cancelling the session must prevent idle retries immediately");
                viewer.Close();
                Tick();
                Require(submissions == before && !presentation!.IsPending,
                    $"{name}: closing the window must dispose its pending output");
                Console.WriteLine($"PASS {name}: bounded busy retries, accepted-only FPS, newest frame, source and output resize, lock, clear, source switch, disconnect, close, and device-removal recovery.");
            }
            finally
            {
                viewer.Close();
            }
            await Task.Yield();
        }
    }

    private static float ReadPreparedBlue(ID3D11Device device, IDXGISwapChain3 chain)
    {
        using var output = chain.GetBuffer<ID3D11Texture2D>(0);
        var description = output.Description;
        using var staging = device.CreateTexture2D(new Texture2DDescription(description.Format, description.Width,
            description.Height, 1, 1, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read, 1, 0, ResourceOptionFlags.None));
        // The device owns and caches this context wrapper.
        var context = device.ImmediateContext;
        context.CopyResource(staging, output);
        var mapped = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            return description.Format == Format.B8G8R8A8_UNorm ? Marshal.ReadByte(mapped.DataPointer) / 255f :
                (float)BitConverter.UInt16BitsToHalf((ushort)Marshal.ReadInt16(mapped.DataPointer, 4));
        }
        finally { context.Unmap(staging, 0); }
    }
}
