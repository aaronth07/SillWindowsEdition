using Microsoft.UI.Xaml.Media.Imaging;
using QRCoder;
using System.Runtime.InteropServices.WindowsRuntime;

namespace Sill.Windows;

internal static class PairingCodeImage
{
    internal static WriteableBitmap Create(string link, double rasterScale = 1)
    {
        using var data = QRCodeGenerator.GenerateQrCode(link, QRCodeGenerator.ECCLevel.M);
        int side = data.ModuleMatrix.Count;
        if (!double.IsFinite(rasterScale) || rasterScale <= 0) rasterScale = 1;
        int scale = Math.Max(1, (int)(200 * rasterScale / side));
        int width = side * scale;
        var bitmap = new WriteableBitmap(width, width);
        using var stream = bitmap.PixelBuffer.AsStream();
        var row = new byte[width * 4];
        foreach (var modules in data.ModuleMatrix)
        {
            for (int x = 0; x < width; x++)
            {
                byte color = modules[x / scale] ? (byte)0 : (byte)255;
                row[x * 4] = row[x * 4 + 1] = row[x * 4 + 2] = color;
                row[x * 4 + 3] = 255;
            }
            for (int y = 0; y < scale; y++) stream.Write(row);
        }
        bitmap.Invalidate();
        return bitmap;
    }
}
