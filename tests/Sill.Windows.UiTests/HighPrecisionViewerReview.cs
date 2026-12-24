using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Sill.Windows.Viewer;

namespace Sill.Windows.UiTests;

public sealed partial class TestApplication
{
    private static async Task CheckHdrPresenterRecoveryAsync(ViewerWindow viewer)
    {
        const int width = 128, height = 72;
        var session = GetPrivateField<CancellationTokenSource>(viewer, "session");
        var catalog = GetPrivateField<RemoteCatalog>(viewer, "currentCatalog");
        var panel = GetPrivateField<SwapChainPanel>(viewer, "hdrPanel");
        void FeedHlg()
        {
            var pixels = ArrayPool<byte>.Shared.Rent(width * height * 3);
            var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(pixels.AsSpan());
            for (int i = 0; i < width * height; i++)
                samples[i] = (ushort)((i % width < width / 2 ? 64 : 940) << 6);
            samples.Slice(width * height, width * height / 2).Fill(512 << 6);
            SetPrivateField(viewer, "latestFrame", new ViewerVideoFrame(pixels, hlg: new(width, height, 0)));
            InvokePrivate(viewer, "PresentLatestFrame");
        }

        GetPrivateField<HdrViewerSurface?>(viewer, "hdrSurface")?.Dispose();
        SetPrivateField(viewer, "hdrSurface", new HdrViewerSurface(panel));
        FeedHlg();
        await UntilAsync(() => GetPrivateField<bool>(viewer, "softwareToneMapping"), "HDR device loss recovered the same frame");
        var bitmap = GetPrivateField<WriteableBitmap>(viewer, "decodedBitmap");
        using (var bytes = bitmap.PixelBuffer.AsStream())
        {
            var black = bytes.ReadByte();
            bytes.Position = (width - 1) * 4;
            if (black != 0 || bytes.ReadByte() < 235 || session.IsCancellationRequested ||
                !GetPrivateField<TextBlock>(viewer, "diagnostics").Text.Contains("software tone mapping", StringComparison.Ordinal))
                throw new InvalidOperationException("HDR device loss dropped the session or produced incorrect SDR pixels.");
        }

        SetPrivateField(viewer, "retryHdrPresenterAt", 0L);
        FeedHlg();
        await UntilAsync(() => !GetPrivateField<bool>(viewer, "presenting"), "HDR presenter retry");
        Console.WriteLine(panel.Visibility == Visibility.Visible
            ? "PASS native scRGB presentation resumed on the same session after device loss."
            : "SKIP scRGB recovery on this output. Software HDR tone mapping remained available.");

        // A queued conversion must never repaint a window after the host locks.
        SetPrivateField(viewer, "retryHdrPresenterAt", long.MaxValue);
        FeedHlg();
        ApplyCatalog(viewer, catalog with { Locked = true });
        await UntilAsync(() => !GetPrivateField<bool>(viewer, "presenting"), "in-flight HDR conversion during host lock");
        if (session.IsCancellationRequested || GetPrivateField<WriteableBitmap?>(viewer, "decodedBitmap") is not null ||
            panel.Visibility == Visibility.Visible)
            throw new InvalidOperationException("An in-flight HDR conversion survived the host privacy boundary.");
        ApplyCatalog(viewer, catalog);
        SetPrivateField(viewer, "retryHdrPresenterAt", 0L);
        Console.WriteLine("PASS same-session HDR device loss, tone-mapped pixels, and privacy during asynchronous recovery.");
    }

    private static async Task CheckHighPrecisionViewerAsync(ViewerWindow viewer)
    {
        const int width = 128, height = 72;
        var originalFallback = GetPrivateField<bool>(viewer, "rgbPresenterFailed");
        long originalRetry = GetPrivateField<long>(viewer, "retryHdrPresenterAt");
        var hdrPanel = GetPrivateField<SwapChainPanel>(viewer, "hdrPanel");
        void PresentRgb()
        {
            var pixels = ArrayPool<byte>.Shared.Rent(width * height * 8);
            for (int i = 0; i < width * height; i++)
            {
                var pixel = pixels.AsSpan(i * 8, 8);
                ushort value = (ushort)((i % width) * 65535 / (width - 1));
                BinaryPrimitives.WriteUInt16LittleEndian(pixel, value);
                BinaryPrimitives.WriteUInt16LittleEndian(pixel[2..], value);
                BinaryPrimitives.WriteUInt16LittleEndian(pixel[4..], value);
                BinaryPrimitives.WriteUInt16LittleEndian(pixel[6..], ushort.MaxValue);
            }
            SetPrivateField(viewer, "latestFrame", new ViewerVideoFrame(pixels, rgb16: new(width, height)));
            InvokePrivate(viewer, "PresentLatestFrame");
            if (!GetPrivateField<bool>(viewer, "receivedHighDepthSdr") || GetPrivateField<int>(viewer, "imageWidth") != width)
                throw new InvalidOperationException("The viewer lost or mislabeled the high-precision SDR frame.");
        }

        try
        {
            PresentRgb();
            bool scRgb = hdrPanel.Visibility == Visibility.Visible;
            Console.WriteLine(scRgb ? "PASS 10-bit SDR in the WinUI scRGB presenter." :
                "SKIP native scRGB presentation on this output. Checking the SDR bitmap fallback.");
            SetPrivateField(viewer, "rgbPresenterFailed", true);
            SetPrivateField(viewer, "retryHdrPresenterAt", Environment.TickCount64 + 5000);
            PresentRgb();
            var bitmap = GetPrivateField<WriteableBitmap>(viewer, "decodedBitmap");
            if (hdrPanel.Visibility != Visibility.Collapsed || bitmap.PixelWidth != width ||
                !GetPrivateField<TextBlock>(viewer, "diagnostics").Text.Contains("8-bit output", StringComparison.Ordinal))
                throw new InvalidOperationException("High-precision presenter failure did not recover in SDR.");
            async Task PresentPlanarAsync()
            {
                var pixels = ArrayPool<byte>.Shared.Rent(width * height * 3);
                var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(pixels.AsSpan());
                words[..(width * height / 2)].Fill(64 << 6);
                words[(width * height / 2)..(width * height)].Fill(940 << 6);
                words.Slice(width * height, width * height / 2).Fill(512 << 6);
                SetPrivateField(viewer, "latestFrame", new ViewerVideoFrame(pixels, sdr10: new(width, height, 0)));
                InvokePrivate(viewer, "PresentLatestFrame");
                await UntilAsync(() => !GetPrivateField<bool>(viewer, "presenting"), "10-bit SDR picture");
                if (!GetPrivateField<bool>(viewer, "receivedHighDepthSdr") || GetPrivateField<bool>(viewer, "softwareToneMapping"))
                    throw new InvalidOperationException("The viewer applied HDR handling to 10-bit SDR.");
            }
            await PresentPlanarAsync();
            using (var planar = bitmap.PixelBuffer.AsStream())
            {
                int black = planar.ReadByte();
                planar.Position = (height - 1) * width * 4;
                if (black != 0 || planar.ReadByte() != 255)
                    throw new InvalidOperationException("The SDR bitmap fallback lost range or row order for P010.");
            }
            if (scRgb)
            {
                SetPrivateField(viewer, "retryHdrPresenterAt", 0L);
                await PresentPlanarAsync();
                if (hdrPanel.Visibility != Visibility.Visible || GetPrivateField<bool>(viewer, "rgbPresenterFailed"))
                    throw new InvalidOperationException("The recovered device did not resume 10-bit SDR presentation.");
            }
            var ordinary = ArrayPool<byte>.Shared.Rent(width * height * 4);
            Array.Clear(ordinary, 0, width * height * 4);
            ordinary[0] = 37;
            ordinary[(height - 1) * width * 4] = 83;
            SetPrivateField(viewer, "latestFrame", new ViewerVideoFrame(ordinary, bgra: new(width, height)));
            InvokePrivate(viewer, "PresentLatestFrame");
            using var rendered = bitmap.PixelBuffer.AsStream();
            var topBlue = rendered.ReadByte();
            rendered.Position = (height - 1) * width * 4;
            if (topBlue != 83 || rendered.ReadByte() != 37)
                throw new InvalidOperationException("SDR bitmap presentation reversed or lost the first and last rows.");
            if (GetPrivateField<bool>(viewer, "receivedHighDepthSdr")) throw new InvalidOperationException("8-bit source retained the 10-bit SDR status.");
        }
        finally
        {
            SetPrivateField(viewer, "rgbPresenterFailed", originalFallback);
            SetPrivateField(viewer, "retryHdrPresenterAt", originalRetry);
        }
    }
}
