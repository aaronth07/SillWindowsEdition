using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sill.Windows.Protocol;

namespace Sill.Windows.Viewer;

// Catalogs are coalesced for rendering. Privacy revocation must survive an
// unavailable catalog being replaced by a later available one.
internal sealed class ComputerPreviewRevocation
{
    private int pending;

    internal bool Pending => Volatile.Read(ref pending) != 0;
    internal void Observe(RemoteCatalog catalog)
    {
        if (!catalog.AllowsInput) Interlocked.Exchange(ref pending, 1);
    }

    internal void Apply(ComputerPreviews previews, string? device, ref ComputerPreview? latest)
    {
        if (Interlocked.Exchange(ref pending, 0) == 0) return;
        previews.Remove(device);
        latest = null;
    }
}

internal sealed partial class ViewerWindow
{
    private readonly ComputerPreviews computerPreviews;
    private readonly ComputerPreviewRevocation previewRevocation = new();
    private string? previewDevice;
    private ComputerPreview? latestPreview;
    private long nextPreviewAt;

    private ComputerPreview? CurrentComputerPreview(ViewerHost host)
    {
        if (!host.IsSaved || client.PairedDevice(host.Address, host.Port) is not { } device) return null;
        if (device != previewDevice) return computerPreviews.Find(device);
        return previewRevocation.Pending || locked || PictureResetIsPending ? null : latestPreview;
    }

    private MenuFlyout ComputerMenu(ViewerHost host)
    {
        var menu = ViewerMenuFlyout();
        var open = new MenuFlyoutItem { Text = "Connect", Icon = new FontIcon { Glyph = "\uE8A7" } };
        open.Click += (_, _) => SelectHost(host);
        menu.Items.Add(open);
        var remove = new MenuFlyoutItem { Text = "Forget pairing…", Icon = new SymbolIcon(Symbol.Delete) };
        remove.Click += async (_, _) =>
        {
            if (session is not null || closing || windowClosed ||
                client.PairedDevice(host.Address, host.Port) is not { } device) return;
            var dialog = new ContentDialog
            {
                XamlRoot = interfaceRoot.XamlRoot,
                Title = $"Forget {host.Name}?",
                Content = "Remove the pairing and its preview from this PC. You may need a new code to reconnect.",
                PrimaryButtonText = "Forget pairing", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close
            };
            try
            {
                if (await dialog.ShowAsync() != ContentDialogResult.Primary || session is not null || closing || windowClosed ||
                    client.PairedDevice(host.Address, host.Port) != device) return;
                RemoveComputer(host.Address, host.Port);
                hostPicker.StartDiscovery();
            }
            catch (Exception error) when (IsSessionError(error) || error is System.Runtime.InteropServices.COMException)
            {
                if (!windowClosed && !closing) ShowConnectionError("Couldn’t remove the pairing. Try again.");
            }
        };
        menu.Items.Add(remove);
        return menu;
    }

    private void RemoveComputer(string endpoint, int number)
    {
        string? device = client.PairedDevice(endpoint, number);
        client.Forget(endpoint, number);
        computerPreviews.Remove(device);
        hostPicker.UpdateHosts();
        refreshCompatibilityControls?.Invoke();
    }

    private void UpdateComputerPreview(ViewerVideoFrame frame)
    {
        // Use only a frame already presented by this viewer. No discovery probe
        // starts a stream. A low sampling rate keeps the decoder queue independent.
        if (!appPreferences.Current.ComputerCards || previewDevice is not { } device ||
            Environment.TickCount64 < nextPreviewAt || previewRevocation.Pending || locked || PictureResetIsPending ||
            currentCatalog is not { AllowsInput: true } || imageWidth <= 0 || imageHeight <= 0 ||
            sources.SelectedItem is not SourceRow { Source.Kind: SourceKind.Window or SourceKind.Desktop }) return;
        nextPreviewAt = Environment.TickCount64 + 3000;
        latestPreview = SampleComputerFrame(device, frame, imageWidth, imageHeight);
    }

    internal static ComputerPreview SampleComputerFrame(string device, ViewerVideoFrame frame, int imageWidth, int imageHeight)
    {
        double ratio = Math.Min(1, Math.Min((double)ComputerPreview.MaxWidth / imageWidth,
            (double)ComputerPreview.MaxHeight / imageHeight));
        int width = Math.Max(1, (int)Math.Round(imageWidth * ratio));
        int height = Math.Max(1, (int)Math.Round(imageHeight * ratio));
        // A single nearest pixel makes small letters break up on computer cards.
        // Limit the sample grid for HDR frames that require per-pixel conversion.
        int grid = Math.Clamp((int)(1 / ratio), 1, frame.Bgra is null ? 2 : 3);
        int count = grid * grid;
        byte[] pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int blue = 0, green = 0, red = 0;
                for (int j = 0; j < grid; j++)
                {
                    int sy = (2 * (y * grid + j) + 1) * imageHeight / (2 * grid * height);
                    for (int i = 0; i < grid; i++)
                    {
                        int sx = (2 * (x * grid + i) + 1) * imageWidth / (2 * grid * width);
                        var sample = ReadFrameColor(frame, sx, sy, imageWidth, imageHeight);
                        blue += sample.B;
                        green += sample.G;
                        red += sample.R;
                    }
                }
                int offset = (y * width + x) * 4;
                pixels[offset] = (byte)((blue + count / 2) / count);
                pixels[offset + 1] = (byte)((green + count / 2) / count);
                pixels[offset + 2] = (byte)((red + count / 2) / count);
                pixels[offset + 3] = 255;
            }
        }
        return new(device, DateTimeOffset.UtcNow, width, height, pixels);
    }

    private void FinishComputerPreview()
    {
        ApplyComputerPreviewRevocation();
        if (previewDevice is { } device)
        {
            if (locked || Volatile.Read(ref latestCatalog) is { AllowsInput: false })
                computerPreviews.Remove(device);
            else if (appPreferences.Current.ComputerCards && latestPreview is { } picture &&
                picture.Device == device && pictureError is null && TryReadPort(out int number) &&
                client.PairedDevice(address.Text, number) == device)
                computerPreviews.Remember(picture);
        }
        latestPreview = null;
        previewDevice = null;
        nextPreviewAt = 0;
    }

    private void ApplyComputerPreviewRevocation() =>
        previewRevocation.Apply(computerPreviews, previewDevice, ref latestPreview);
}
