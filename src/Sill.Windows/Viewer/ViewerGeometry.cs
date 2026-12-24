using Windows.Foundation;

namespace Sill.Windows.Viewer;

internal enum ViewerPictureSize { Fit, Fill, ActualPixels }

internal static class ViewerGeometry
{
    internal static Point? MapPointer(Point pointer, double stageWidth, double stageHeight,
        int imageWidth, int imageHeight, ViewerPictureSize size, double rasterizationScale, bool clamp, bool alignLeading = false)
    {
        if (!double.IsFinite(pointer.X) || !double.IsFinite(pointer.Y) ||
            !double.IsFinite(stageWidth) || !double.IsFinite(stageHeight) || stageWidth <= 0 || stageHeight <= 0 ||
            imageWidth <= 0 || imageHeight <= 0 || !double.IsFinite(rasterizationScale) || rasterizationScale <= 0)
            return null;
        double zoom = size == ViewerPictureSize.Fill
            ? Math.Max(stageWidth / imageWidth, stageHeight / imageHeight)
            : Math.Min(stageWidth / imageWidth, stageHeight / imageHeight);
        double width = size == ViewerPictureSize.ActualPixels ? imageWidth / rasterizationScale : imageWidth * zoom;
        double height = size == ViewerPictureSize.ActualPixels ? imageHeight / rasterizationScale : imageHeight * zoom;
        double left = alignLeading && size == ViewerPictureSize.Fill ? 0 : (stageWidth - width) / 2;
        double top = alignLeading && size == ViewerPictureSize.Fill ? 0 : (stageHeight - height) / 2;
        double x = (pointer.X - left) / width;
        double y = (pointer.Y - top) / height;
        if (!clamp && (pointer.X < 0 || pointer.Y < 0 || pointer.X > stageWidth || pointer.Y > stageHeight || x is < 0 or > 1 || y is < 0 or > 1))
            return null;
        return new(Math.Clamp(x, 0, 1), Math.Clamp(y, 0, 1));
    }
}
