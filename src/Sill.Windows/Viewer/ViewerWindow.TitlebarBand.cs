using Sill.Windows.Protocol;
using Windows.Foundation;

namespace Sill.Windows.Viewer;

internal sealed partial class ViewerWindow
{
    private TitlebarBand? titlebarBand;

    private void ObserveTitlebar(ViewerVideoFrame frame, int width, int height)
    {
        if (currentCatalog is not { } catalog || MacCompatibility.IsWindowsCatalog(catalog) ||
            sources.SelectedItem is not SourceRow { Source.Kind: SourceKind.Window } selection ||
            SourceChoice.Parse(catalog.Active) != selection.Source)
        { titlebarBand = null; return; }
        long now = Environment.TickCount64;
        if (titlebarBand?.Window == selection.Source.Id && now < titlebarBand.RefreshAt) return;
        var window = catalog.Windows.FirstOrDefault(w => w.Id == selection.Source.Id);
        if (window is null) { titlebarBand = null; return; }

        // The upstream catalog reports window size in Mac points, independently
        // of Retina capture scale, video resolution and Windows display scaling.
        int pointsWide = window.Width is > 0 and <= 65536 ? window.Width : width;
        int pointsHigh = window.Height is > 0 and <= 65536 ? window.Height : height;
        if (titlebarBand is not { } band || band.Window != window.Id ||
            band.Width != pointsWide || band.Height != pointsHigh)
            titlebarBand = band = new TitlebarBand(window.Id, pointsWide, pointsHigh);
        band.Update(frame, width, height);
        band.RefreshAt = now + (isSeamless && !HasSeamlessTitleStrip ? 100 : 400);
    }

    // Keep only a small luminance map of the toolbar. It is discarded on
    // source change and lock, and never sent to the host or saved to disk.
    internal sealed class TitlebarBand
    {
        internal uint Window { get; }
        internal int Width { get; }
        internal int Height { get; }
        internal long RefreshAt { get; set; }
        private readonly int columns, rows;
        private readonly byte[] values;

        internal TitlebarBand(uint window, int width, int height)
        {
            Window = window;
            Width = width;
            Height = height;
            columns = Math.Clamp(width / 2, 1, 600);
            rows = Math.Clamp(height, 1, 56);
            values = new byte[columns * rows];
        }

        internal void Update(ViewerVideoFrame frame, int width, int height)
        {
            for (int row = 0; row < rows; row++)
            {
                int y = (2 * row + 1) * height / (2 * Height);
                for (int col = 0; col < columns; col++)
                {
                    int x = (2 * col + 1) * width / (2 * columns);
                    var color = ReadFrameColor(frame, x, y, width, height);
                    values[row * columns + col] = (byte)((color.R * 3 + color.G * 6 + color.B) / 10);
                }
            }
        }

        internal bool ClearAt(Point normalized)
        {
            double x = normalized.X * Width, y = normalized.Y * Height;
            if (!double.IsFinite(x) || !double.IsFinite(y) ||
                x < Math.Min(82, Width * .25) || x >= Width - 8 || y < 0 ||
                y >= Math.Min(38, Height * .25) || rows < 20) return false;
            int middle = (int)y;
            int center = Math.Clamp((int)(normalized.X * columns), 0, columns - 1);
            int radius = Math.Max(2, (int)Math.Ceiling(8d * columns / Width));
            int first = Math.Max(0, center - radius), last = Math.Min(columns - 1, center + radius);
            int boxed = 0, details = 0;
            for (int col = first; col <= last; col++)
            {
                int At(int row) => values[row * columns + col];
                int tone = At(middle);
                bool above = false, below = false, detail = false;
                for (int r = 2; r < rows; r++)
                {
                    int change = Math.Abs(At(r) - tone);
                    if (change > 26 && Math.Abs(r - middle) <= 7) detail = true;
                    if (change < 8) continue;
                    if (r < middle) above = true;
                    if (r > middle) below = true;
                }
                // Fields with no text under the pointer still have a fill or
                // outline above and below it. Toolbar glyphs have local detail.
                if (above && below) boxed++;
                if (detail) details++;
            }
            int samples = last - first + 1;
            return boxed * 2 < samples && details * 4 < samples;
        }
    }
}
