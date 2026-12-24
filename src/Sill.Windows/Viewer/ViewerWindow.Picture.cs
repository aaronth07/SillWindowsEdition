using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Sill.Windows.Viewer;

internal sealed partial class ViewerWindow
{
    private readonly ImageBrush seamlessPictureBrush = new()
    {
        Stretch = Stretch.UniformToFill, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top
    };
    private readonly Border seamlessPicture = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };

    private void SetSdrPicture(ImageSource? source)
    {
        if (ReferenceEquals(picture.Source, source)) return;
        picture.Source = source;
        seamlessPictureBrush.ImageSource = source;
    }
}
