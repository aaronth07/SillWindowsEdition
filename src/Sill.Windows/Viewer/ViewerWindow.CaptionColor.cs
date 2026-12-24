using Windows.UI;
using Sill.Windows.Protocol;
using Microsoft.UI.Xaml.Media;

namespace Sill.Windows.Viewer;

internal static class ViewerCaptionColor
{
    // Sample across the top edge. Ignore the corners and use medians so a traffic light,
    // document icon, or a few letters do not determine the color of the Windows caption.
    internal static Color? FromTopRow(ReadOnlySpan<byte> bgra)
    {
        const int width = 32;
        const int margin = 4;
        const int count = width - 2 * margin;
        if (bgra.Length < width * 4) return null;
        Span<byte> red = stackalloc byte[count];
        Span<byte> green = stackalloc byte[count];
        Span<byte> blue = stackalloc byte[count];
        for (int i = 0; i < count; i++)
        {
            int pixel = (i + margin) * 4;
            blue[i] = bgra[pixel];
            green[i] = bgra[pixel + 1];
            red[i] = bgra[pixel + 2];
        }
        red.Sort(); green.Sort(); blue.Sort();
        return Color.FromArgb(255, red[count / 2], green[count / 2], blue[count / 2]);
    }
}

internal sealed partial class ViewerWindow
{
    private readonly SolidColorBrush sampledCaptionBrush = new();

    private void ResetCaptionSample()
    {
        if (seamlessCaptionColor.HasValue) SetSeamlessCaptionColor(null);
    }

    private void ObserveFrameColors(ViewerVideoFrame frame)
    {
        // A stationary app may send only a single frame. Retain its edge colors so
        // entering seamless mode or changing the title strip never needs another frame.
        if (windowClosed || locked || sources.SelectedItem is not SourceRow { Source.Kind: SourceKind.Window }) return;
        int width = frame.Bgra?.Width ?? frame.Rgb16?.Width ?? frame.Sdr10?.Width ?? frame.Hlg!.Value.Width;
        int height = frame.Bgra?.Height ?? frame.Rgb16?.Height ?? frame.Sdr10?.Height ?? frame.Hlg!.Value.Height;
        ObserveTitlebar(frame, width, height);
        double scale = stage.XamlRoot?.RasterizationScale ?? 1;
        double zoom = EffectivePictureSize switch
        {
            ViewerPictureSize.Fill => Math.Max(stage.ActualWidth / width, stage.ActualHeight / height),
            ViewerPictureSize.Fit => Math.Min(stage.ActualWidth / width, stage.ActualHeight / height),
            _ => 1 / scale
        };
        int inset = (int)Math.Clamp(Math.Ceiling((ViewerCornerMaskGeometry.CornerRadius + 2) /
            (zoom > 0 ? zoom : 1)), 1, Math.Max(width, height));
        for (int i = 0; i < cornerPatches.Length; i++)
        {
            bool right = i is 1 or 2, bottom = i >= 2;
            int x = Math.Min(inset, (width - 1) / 2);
            int y = Math.Min(inset, (height - 1) / 2);
            int edge = Math.Min(2, y);
            var color = ReadFrameColor(frame, right ? width - 1 - x : x, bottom ? height - 1 - edge : edge, width, height);
            if (cornerColors[i].Color != color) cornerColors[i].Color = color;
            if ((i >= 2 || !(glassCorners || acrylicCorners)) && !ReferenceEquals(cornerPatches[i].Background, cornerColors[i]))
                cornerPatches[i].Background = cornerColors[i];
        }

        Span<byte> samples = stackalloc byte[32 * 4];
        for (int i = 0; i < 32; i++)
        {
            var color = ReadFrameColor(frame, i * width / 32, Math.Min(height - 1, i % 8), width, height);
            samples[i * 4] = color.B;
            samples[i * 4 + 1] = color.G;
            samples[i * 4 + 2] = color.R;
        }
        var caption = ViewerCaptionColor.FromTopRow(samples);
        if (caption != seamlessCaptionColor) SetSeamlessCaptionColor(caption);
    }

    private static Color ReadFrameColor(ViewerVideoFrame frame, int x, int y, int width, int height)
    {
        var data = frame.Data.AsSpan();
        if (frame.Rgb16 is not null)
        {
            var rgb = data.Slice((y * width + x) * 8, 6);
            return Color.FromArgb(255, Channel(rgb), Channel(rgb[2..]), Channel(rgb[4..]));
        }
        if (frame.Bgra is { } bgra)
        {
            int offset = ((bgra.TopDown ? y : height - 1 - y) * width + x) * 4;
            return Color.FromArgb(255, data[offset + 2], data[offset + 1], data[offset]);
        }

        var planar = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(data);
        uint color = frame.Sdr10 is { } sdr ? sdr.Sample(planar, x, y) : HlgSdrBitmap.Sample(planar, frame.Hlg!.Value, x, y);
        return Color.FromArgb(255, (byte)(color >> 16), (byte)(color >> 8), (byte)color);

        static byte Channel(ReadOnlySpan<byte> data) =>
            Rgb16VideoFormat.ToSrgb(System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(data));
    }
}
