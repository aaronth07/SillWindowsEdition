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
    // Keep the mask on a stable parent. Images and swap chains can change layout
    // or replace each other without changing the frame dimensions.
    private readonly Grid pictureLayer = new() { IsHitTestVisible = false };
    private RectangleClip? pictureCornerClip;
    private CompositionBorderMode? previousPictureBorderMode;
    private readonly Border pictureEdge = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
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
        // Draw inside the picture, independently of the stream, hit testing and
        // window activation. The canvas does not participate in picture sizing.
        video.Children.Add(new Canvas { IsHitTestVisible = false, Children = { pictureEdge } });
        video.ActualThemeChanged += (_, _) => UpdateWindowCornerMasks();
        video.Loaded += (_, _) => UpdateWindowCornerMasks();
        pictureLayer.SizeChanged += (_, _) => UpdateWindowCornerMasks();
        foreach (var panel in new[] { hdrPanel, scaledPicturePanel })
        {
            panel.SizeChanged += (_, _) => UpdateWindowCornerMasks();
            panel.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => UpdateWindowCornerMasks());
        }
    }

    private void UpdateWindowCornerMasks()
    {
        if (windowClosed) return;
        // The selector can temporarily be empty or keep its old selection while open.
        var active = currentCatalog is { } catalog ? SourceChoice.Parse(catalog.Active) : null;
        var source = active?.Kind ?? (sources.SelectedItem as SourceRow)?.Source.Kind ?? SourceKind.None;
        double scale = stage.XamlRoot?.RasterizationScale ?? 1;
        var bounds = ViewerCornerMaskGeometry.ShouldMaskSource(source, imageWidth, imageHeight)
            ? PictureBounds(scale) : null;
        PositionCornerFill(bounds, source);
        PositionPictureEdge(bounds, scale);
        ApplyCornerClip(bounds);
    }

    private ViewerRoundedClip? PictureBounds(double scale)
    {
        double width = pictureLayer.ActualWidth, height = pictureLayer.ActualHeight;
        if (width <= 0 || height <= 0) return null;
        // Both swap chains are centered. Their output size can change independently
        // of the viewport. Use the topmost visible panel during a renderer switch.
        var panel = scaledPicturePanel.Visibility == Visibility.Visible ? scaledPicturePanel : hdrPanel;
        if (panel.Visibility != Visibility.Visible || panel.ActualWidth <= 0 || panel.ActualHeight <= 0)
            return ViewerCornerMaskGeometry.ForPicture(width, height, imageWidth, imageHeight, EffectivePictureSize, scale, isSeamless);

        var local = ViewerCornerMaskGeometry.ForPicture(panel.ActualWidth, panel.ActualHeight,
            imageWidth, imageHeight, EffectivePictureSize, scale, isSeamless);
        if (local is not { } bounds) return null;
        double x = (width - panel.ActualWidth) / 2, y = (height - panel.ActualHeight) / 2;
        return bounds with { Left = bounds.Left + x, Right = bounds.Right + x,
            Top = bounds.Top + y, Bottom = bounds.Bottom + y };
    }

    private void PositionPictureEdge(ViewerRoundedClip? geometry, double scale)
    {
        if (isSeamless || isFullScreen || locked || geometry is not { } bounds)
        {
            pictureEdge.Visibility = Visibility.Collapsed;
            return;
        }
        var color = AppAppearance.HighContrast ? new global::Windows.UI.ViewManagement.UISettings().GetColorValue(
            global::Windows.UI.ViewManagement.UIColorType.Foreground) : stage.ActualTheme == ElementTheme.Light
            ? global::Windows.UI.Color.FromArgb(42, 0, 0, 0) : global::Windows.UI.Color.FromArgb(46, 255, 255, 255);
        if (pictureEdge.BorderBrush is not SolidColorBrush brush || brush.Color != color)
            pictureEdge.BorderBrush = new SolidColorBrush(color);
        pictureEdge.BorderThickness = new Thickness(1 / Math.Max(1, scale));
        pictureEdge.CornerRadius = new CornerRadius(bounds.TopLeftRadius, bounds.TopRightRadius,
            bounds.BottomRightRadius, bounds.BottomLeftRadius);
        pictureEdge.Width = bounds.Right - bounds.Left;
        pictureEdge.Height = bounds.Bottom - bounds.Top;
        Canvas.SetLeft(pictureEdge, bounds.Left);
        Canvas.SetTop(pictureEdge, bounds.Top);
        pictureEdge.Visibility = Visibility.Visible;
    }

    private void PositionCornerFill(ViewerRoundedClip? geometry, SourceKind source)
    {
        bool fill = ViewerCornerMaskGeometry.ShouldFillCorners(isSeamless, source, imageWidth, imageHeight);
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

    private void ApplyCornerClip(ViewerRoundedClip? geometry)
    {
        if (pictureLayer.XamlRoot is null) return;
        var visual = ElementCompositionPreview.GetElementVisual(pictureLayer);
        if (geometry is not { } bounds)
        {
            if (previousPictureBorderMode is { } previous)
            {
                visual.Clip = null;
                visual.BorderMode = previous;
                previousPictureBorderMode = null;
            }
            return;
        }

        previousPictureBorderMode ??= visual.BorderMode;
        visual.BorderMode = CompositionBorderMode.Soft;
        var clip = pictureCornerClip ??= visual.Compositor.CreateRectangleClip();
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
        ApplyCornerClip(null);
        pictureCornerClip?.Dispose();
        pictureCornerClip = null;
    }
}
