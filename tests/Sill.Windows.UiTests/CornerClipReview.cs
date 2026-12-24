using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Sill.Windows.Viewer;
using Windows.Foundation;
using Windows.Graphics.Imaging;

namespace Sill.Windows.UiTests;

public sealed partial class TestApplication
{
    private static async Task CheckCornerClipHarnessAsync()
    {
        var window = new Window();
        var probe = new Grid { Background = new SolidColorBrush(Colors.Lime) };
        probe.Children.Add(new Border { Width = 6, Height = 6, HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top, Background = new SolidColorBrush(Colors.Black) });
        window.Content = probe;
        byte[] pixels = await RenderPixelsAsync(probe, 64, 64);
        var visual = ElementCompositionPreview.GetElementVisual(probe);
        var clip = visual.Compositor.CreateRectangleClip();
        try
        {
            clip.Left = clip.Top = 0;
            clip.Right = clip.Bottom = 64;
            clip.TopLeftRadius = clip.TopRightRadius = clip.BottomRightRadius = clip.BottomLeftRadius
                = new Vector2((float)ViewerCornerMaskGeometry.CornerRadius);
            visual.BorderMode = Microsoft.UI.Composition.CompositionBorderMode.Soft;
            visual.Clip = clip;

            pixels = await RenderPixelsAsync(probe, 64, 64);
            Pixel center = At(pixels, 64, 32, 32);
            Pixel roundedCorner = At(pixels, 64, 5, 5);
            Pixel flatTop = At(pixels, 64, 32, 2);
            int partial = 0;
            for (int y = 0; y < 24; y++)
                for (int x = 0; x < 24; x++)
                    if (At(pixels, 64, x, y).Alpha is > 4 and < 251) partial++;
            Console.WriteLine($"Rounded clip coverage includes {partial} partially covered pixels at the top-left corner.");
            if (partial < 16) throw new InvalidDataException("The rounded edge lost antialiasing.");
            if (center.Alpha < 200 || center.Green < 200)
                throw new InvalidDataException("Right and Bottom at the visual width and height did not preserve the synthetic image center.");
            if (roundedCorner.Alpha > 40 || roundedCorner.Green > 40 || flatTop.Alpha < 200 || flatTop.Green < 200)
                throw new InvalidDataException("The composition clip did not preserve a flat edge while clearing the rounded synthetic corner.");

            clip.Right = clip.Bottom = 0;
            pixels = await RenderPixelsAsync(probe, 64, 64);
            Pixel zeroBoundsCenter = At(pixels, 64, 32, 32);
            if (zeroBoundsCenter.Alpha > 40 || zeroBoundsCenter.Green > 40)
                throw new InvalidDataException("Zero local edge bounds unexpectedly retained the synthetic image.");

            Console.WriteLine("PASS rendered RectangleClip edge-coordinate and rounded-corner pixels; zero edge bounds clip the image.");
        }
        finally
        {
            visual.Clip = null;
            clip.Dispose();
            window.Close();
        }
    }

    private static async Task<byte[]> RenderPixelsAsync(FrameworkElement target, int width, int height)
    {
        target.Width = width;
        target.Height = height;
        target.Measure(new Size(width, height));
        target.Arrange(new Rect(0, 0, width, height));
        target.UpdateLayout();
        await Task.Delay(220);
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(target, width, height).AsTask().WaitAsync(TimeSpan.FromSeconds(8));
        if (bitmap.PixelWidth != width || bitmap.PixelHeight != height)
            throw new InvalidDataException("The synthetic clip surface did not render at the requested size.");
        return (await bitmap.GetPixelsAsync()).ToArray();
    }

    private static Pixel At(byte[] pixels, int width, int x, int y)
    {
        int offset = checked((y * width + x) * 4);
        return new(pixels[offset], pixels[offset + 1], pixels[offset + 2], pixels[offset + 3]);
    }

    private readonly record struct Pixel(byte Blue, byte Green, byte Red, byte Alpha);
}
