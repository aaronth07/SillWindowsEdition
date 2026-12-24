using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;

namespace Sill.Windows.UiTests;

public sealed partial class TestApplication
{
    // Never capture the user's desktop. Render the viewer at its real size,
    // then show the generated window on an empty backdrop in a second XAML root.
    private static async Task RenderOnDesktopAsync(Grid root, int width, int height, string path)
    {
        var original = root.Background;
        var transform = root.RenderTransform;
        var surface = new RenderTargetBitmap();
        try
        {
            root.Background = new SolidColorBrush(AppAppearance.Neutral(root.ActualTheme));
            // Sample the native layout at higher density for the desktop view.
            const int density = 2;
            root.RenderTransform = new ScaleTransform { ScaleX = density, ScaleY = density };
            root.UpdateLayout();
            await Task.Delay(160);
            await surface.RenderAsync(root, width * density, height * density)
                .AsTask().WaitAsync(TimeSpan.FromSeconds(8));
        }
        finally { root.RenderTransform = transform; root.Background = original; }
        var host = new Window();
        try
        {
            var desktop = new Grid { Background = new LinearGradientBrush
            {
                StartPoint = new(0, 0), EndPoint = new(.75, 1),
                GradientStops = { new GradientStop { Color = Color.FromArgb(255, 81, 106, 130), Offset = 0 },
                    new GradientStop { Color = Color.FromArgb(255, 44, 61, 82), Offset = 1 } }
            }};
            var image = new Image { Source = surface, Stretch = Stretch.Fill, Width = width, Height = height };
            var frame = new Grid { Width = width, Height = height, Children = { image },
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            frame.Shadow = new ThemeShadow();
            frame.Translation = new Vector3(0, 0, 32);
            desktop.Children.Add(frame);
            host.Content = desktop;
            var visual = ElementCompositionPreview.GetElementVisual(frame);
            var clip = visual.Compositor.CreateRectangleClip();
            clip.Right = width;
            clip.Bottom = height;
            clip.TopLeftRadius = clip.TopRightRadius = clip.BottomLeftRadius = clip.BottomRightRadius = new(8);
            visual.BorderMode = CompositionBorderMode.Soft;
            visual.Clip = clip;
            await RenderAsync(desktop, width + 160, height + 128, path);
        }
        finally { host.Close(); }
    }
}
