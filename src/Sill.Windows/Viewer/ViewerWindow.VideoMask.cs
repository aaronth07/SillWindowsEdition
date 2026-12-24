using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Sill.Windows.Protocol;

namespace Sill.Windows.Viewer;

// The Windows App SDK 2.6.5 compositor renders Right and Bottom as local edge coordinates.
internal readonly record struct ViewerRoundedClip(double Left, double Top, double Right, double Bottom,
    double TopLeftRadius, double TopRightRadius, double BottomRightRadius, double BottomLeftRadius);

internal static class ViewerCornerMaskGeometry
{
    // ScreenCaptureKit can encode black around the larger macOS window corners.
    internal const double CornerRadius = 24;

    internal static bool ShouldMaskSource(SourceKind source, int imageWidth, int imageHeight)
        => source == SourceKind.Window && imageWidth > 0 && imageHeight > 0;

    internal static bool ShouldFillCorners(bool seamless, SourceKind source, int imageWidth, int imageHeight)
        => seamless && ShouldMaskSource(source, imageWidth, imageHeight);

    internal static ViewerRoundedClip? ForPicture(double elementWidth, double elementHeight, int imageWidth, int imageHeight,
        ViewerPictureSize size, double rasterizationScale, bool alignLeading)
    {
        if (!double.IsFinite(elementWidth) || !double.IsFinite(elementHeight) || elementWidth <= 0 || elementHeight <= 0 ||
            imageWidth <= 0 || imageHeight <= 0 || !double.IsFinite(rasterizationScale) || rasterizationScale <= 0)
            return null;

        double zoom = size == ViewerPictureSize.Fill
            ? Math.Max(elementWidth / imageWidth, elementHeight / imageHeight)
            : Math.Min(elementWidth / imageWidth, elementHeight / imageHeight);
        double contentWidth = size == ViewerPictureSize.ActualPixels ? imageWidth / rasterizationScale : imageWidth * zoom;
        double contentHeight = size == ViewerPictureSize.ActualPixels ? imageHeight / rasterizationScale : imageHeight * zoom;
        double left = alignLeading && size == ViewerPictureSize.Fill ? 0 : (elementWidth - contentWidth) / 2;
        double top = alignLeading && size == ViewerPictureSize.Fill ? 0 : (elementHeight - contentHeight) / 2;
        double right = left + contentWidth;
        double bottom = top + contentHeight;
        double radius = Math.Min(CornerRadius, Math.Min(contentWidth, contentHeight) / 2);

        static bool Intersects(double left, double top, double right, double bottom, double width, double height)
            => left < width && right > 0 && top < height && bottom > 0;

        double topLeftRadius = Intersects(left, top, left + radius, top + radius, elementWidth, elementHeight) ? radius : 0;
        double topRightRadius = Intersects(right - radius, top, right, top + radius, elementWidth, elementHeight) ? radius : 0;
        double bottomRightRadius = Intersects(right - radius, bottom - radius, right, bottom, elementWidth, elementHeight) ? radius : 0;
        double bottomLeftRadius = Intersects(left, bottom - radius, left + radius, bottom, elementWidth, elementHeight) ? radius : 0;
        return new(left, top, right, bottom, topLeftRadius, topRightRadius, bottomRightRadius, bottomLeftRadius);
    }
}

internal sealed partial class ViewerWindow
{
    private RectangleClip? pictureCornerClip, seamlessCornerClip, hdrCornerClip, scaledPictureCornerClip;
    private readonly Canvas cornerFill = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly Border[] cornerPatches = [new(), new(), new(), new()];
    private readonly Microsoft.UI.Xaml.Media.SolidColorBrush[] cornerColors = [new(), new(), new(), new()];
    private readonly Border[] topCornerSheens = [new() { IsHitTestVisible = false }, new() { IsHitTestVisible = false }];
    private bool glassCorners, acrylicCorners;

    private void UpdateTopCornerMaterial(bool glass, bool acrylic)
    {
        glassCorners = glass;
        acrylicCorners = acrylic;
        for (int i = 0; i < 2; i++)
        {
            if (glass)
            {
                cornerPatches[i].ClearValue(Border.BackgroundProperty);
                cornerPatches[i].Style = (Style)Application.Current.Resources["SeamlessGlassStyle"];
            }
            else cornerPatches[i].Background = acrylic ? null : cornerColors[i];
            topCornerSheens[i].Visibility = glass ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ConfigureVideoCornerMask(Grid video)
    {
        for (int i = 0; i < cornerPatches.Length; i++) cornerFill.Children.Add(cornerPatches[i]);
        for (int i = 0; i < 2; i++)
        {
            topCornerSheens[i].Background = CreateGlassHighlight();
            cornerPatches[i].Child = topCornerSheens[i];
        }
        video.Children.Insert(0, cornerFill);
        video.Loaded += (_, _) => UpdateWindowCornerMasks();
        video.SizeChanged += (_, _) => UpdateWindowCornerMasks();
        // A source resize can rearrange its surface without changing the outer video area.
        foreach (FrameworkElement surface in new FrameworkElement[] { picture, seamlessPicture, hdrPanel, scaledPicturePanel })
            surface.SizeChanged += (_, _) => UpdateWindowCornerMasks();
    }

    private void UpdateWindowCornerMasks()
    {
        if (windowClosed) return;
        bool enabled = ViewerCornerMaskGeometry.ShouldMaskSource(
            (sources.SelectedItem as SourceRow)?.Source.Kind ?? SourceKind.None, imageWidth, imageHeight);
        double scale = stage.XamlRoot?.RasterizationScale ?? 1;
        ViewerRoundedClip? PictureClip(FrameworkElement element)
        {
            if (!enabled || element.XamlRoot is null) return null;
            double width = ElementSize(element.ActualWidth, element.Width, stage.ActualWidth);
            double height = ElementSize(element.ActualHeight, element.Height, stage.ActualHeight);
            return ViewerCornerMaskGeometry.ForPicture(width, height, imageWidth, imageHeight, EffectivePictureSize, scale, isSeamless);
        }

        var bounds = enabled ? ViewerCornerMaskGeometry.ForPicture(stage.ActualWidth, stage.ActualHeight,
            imageWidth, imageHeight, EffectivePictureSize, scale, isSeamless) : null;
        PositionCornerFill(bounds);
        ApplyCornerClip(picture, ref pictureCornerClip, PictureClip(picture));
        ApplyCornerClip(seamlessPicture, ref seamlessCornerClip, PictureClip(seamlessPicture));
        ApplyCornerClip(hdrPanel, ref hdrCornerClip, PictureClip(hdrPanel));
        ApplyCornerClip(scaledPicturePanel, ref scaledPictureCornerClip, PictureClip(scaledPicturePanel));
    }

    private void PositionCornerFill(ViewerRoundedClip? geometry)
    {
        bool fill = ViewerCornerMaskGeometry.ShouldFillCorners(isSeamless,
            (sources.SelectedItem as SourceRow)?.Source.Kind ?? SourceKind.None, imageWidth, imageHeight);
        cornerFill.Visibility = fill && geometry is not null ? Visibility.Visible : Visibility.Collapsed;
        if (geometry is not { } bounds) return;
        Place(cornerPatches[0], bounds.Left, bounds.Top, bounds.TopLeftRadius);
        Place(cornerPatches[1], bounds.Right - bounds.TopRightRadius, bounds.Top, bounds.TopRightRadius);
        Place(cornerPatches[2], bounds.Right - bounds.BottomRightRadius, bounds.Bottom - bounds.BottomRightRadius, bounds.BottomRightRadius);
        Place(cornerPatches[3], bounds.Left, bounds.Bottom - bounds.BottomLeftRadius, bounds.BottomLeftRadius);

        static void Place(Border patch, double left, double top, double radius)
        {
            patch.Visibility = radius > 0 ? Visibility.Visible : Visibility.Collapsed;
            patch.Width = patch.Height = radius;
            Canvas.SetLeft(patch, left);
            Canvas.SetTop(patch, top);
        }
    }

    private static double ElementSize(double actual, double requested, double fallback)
        => double.IsFinite(actual) && actual > 0 ? actual : double.IsFinite(requested) && requested > 0 ? requested : fallback;

    private static void ApplyCornerClip(UIElement element, ref RectangleClip? clip, ViewerRoundedClip? geometry)
    {
        if (element.XamlRoot is null) return;
        var visual = ElementCompositionPreview.GetElementVisual(element);
        if (geometry is not { } bounds)
        {
            if (clip is not null) visual.Clip = null;
            return;
        }

        clip ??= visual.Compositor.CreateRectangleClip();
        clip.Left = (float)bounds.Left;
        clip.Top = (float)bounds.Top;
        clip.Right = (float)bounds.Right;
        clip.Bottom = (float)bounds.Bottom;
        clip.TopLeftRadius = Radius(bounds.TopLeftRadius);
        clip.TopRightRadius = Radius(bounds.TopRightRadius);
        clip.BottomRightRadius = Radius(bounds.BottomRightRadius);
        clip.BottomLeftRadius = Radius(bounds.BottomLeftRadius);
        visual.Clip = clip;

        static Vector2 Radius(double value) => new((float)value, (float)value);
    }

    private void DisposeWindowCornerMasks()
    {
        Release(picture, ref pictureCornerClip);
        Release(seamlessPicture, ref seamlessCornerClip);
        Release(hdrPanel, ref hdrCornerClip);
        Release(scaledPicturePanel, ref scaledPictureCornerClip);

        static void Release(UIElement element, ref RectangleClip? clip)
        {
            if (clip is null) return;
            if (element.XamlRoot is not null) ElementCompositionPreview.GetElementVisual(element).Clip = null;
            clip.Dispose();
            clip = null;
        }
    }
}
