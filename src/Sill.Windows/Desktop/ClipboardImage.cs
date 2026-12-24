using System.Buffers.Binary;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Sill.Windows.Desktop;

// Decode only bounded first frames. Clipboard images never need an unbounded animation or bitmap.
internal static class ClipboardImage
{
    internal const int MaxBytes = 8 << 20;
    internal const int AwayBytes = 2 << 20;
    internal const int MaxDimension = 8192;
    internal const int MaxPixels = 16 * 1024 * 1024;
    internal const int MaxBitmapBytes = MaxPixels * 4 + 124;

    internal static bool IsImage(ReadOnlySpan<byte> data) =>
        data.Length is > 8 and <= MaxBytes &&
        (data.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
         data.StartsWith(new byte[] { 255, 216, 255 }));

    internal static bool Dimensions(int width, int height) => width is > 0 and <= MaxDimension &&
        height is > 0 and <= MaxDimension && (long)width * height <= MaxPixels;

    internal static bool TryDecode(byte[] data, out BitmapSource? bitmap)
    {
        bitmap = null;
        if (!IsImage(data)) return false;
        try
        {
            using var input = new MemoryStream(data, false);
            var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.OnDemand);
            if (decoder.Frames.Count == 0) return false;
            BitmapSource frame = decoder.Frames[0];
            if (!Dimensions(frame.PixelWidth, frame.PixelHeight)) return false;
            if (decoder.Frames[0].Metadata is BitmapMetadata metadata)
            {
                ushort orientation = 1;
                try
                {
                    if (metadata.GetQuery("/app1/ifd/{ushort=274}") is ushort value) orientation = value;
                }
                catch (Exception error) when (error is NotSupportedException or System.Runtime.InteropServices.COMException) { }
                Transform? transform = orientation switch
                {
                    2 => new ScaleTransform(-1, 1),
                    3 => new RotateTransform(180),
                    4 => new ScaleTransform(1, -1),
                    5 => new MatrixTransform(0, 1, 1, 0, 0, 0),
                    6 => new RotateTransform(90),
                    7 => new MatrixTransform(0, -1, -1, 0, 0, 0),
                    8 => new RotateTransform(270),
                    _ => null
                };
                if (transform is not null) frame = new TransformedBitmap(frame, transform);
            }
            if (frame.Format != PixelFormats.Bgra32) frame = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            // Own the pixels before disposing the stream. This is also the complete decoding check.
            int stride = checked(frame.PixelWidth * 4);
            var pixels = new byte[checked(stride * frame.PixelHeight)];
            frame.CopyPixels(pixels, stride, 0);
            bitmap = BitmapSource.Create(frame.PixelWidth, frame.PixelHeight, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
            bitmap.Freeze();
            return true;
        }
        catch (Exception error) when (error is ArgumentException or FormatException or InvalidOperationException or IOException or NotSupportedException or System.Runtime.InteropServices.COMException or OverflowException)
        { return false; }
    }

    internal static byte[]? Fit(byte[] data, int limit = MaxBytes)
    {
        if (!TryDecode(data, out var bitmap)) return null;
        if (data.Length <= limit) return data;
        return Encode(bitmap!, limit);
    }

    internal static byte[]? Encode(BitmapSource bitmap, int limit = MaxBytes)
    {
        if (!Dimensions(bitmap.PixelWidth, bitmap.PixelHeight)) return null;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            using var output = new MemoryStream();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            encoder.Save(output);
            if (output.Length <= limit) return output.ToArray();
            double scale = Math.Max(0.5, Math.Sqrt((double)limit / output.Length) * 0.9);
            if (bitmap.PixelWidth * scale < 1 || bitmap.PixelHeight * scale < 1) return null;
            bitmap = new TransformedBitmap(bitmap, new ScaleTransform(scale, scale));
            bitmap.Freeze();
        }
        return null;
    }

    internal static bool TryFromDib(byte[] data, out byte[]? png)
    {
        png = null;
        if (data.Length < 40 || data.Length > MaxBitmapBytes) return false;
        uint header = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (header is not (40 or 108 or 124) || data.Length < header) return false;
        int width = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4));
        int signedHeight = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(8));
        if (signedHeight == int.MinValue || !Dimensions(width, Math.Abs(signedHeight))) return false;
        int height = Math.Abs(signedHeight);
        ushort planes = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(12));
        ushort bits = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(14));
        uint compression = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(16));
        if (planes != 1 || bits is not (24 or 32) || compression is not (0 or 3) || compression == 3 && bits != 32) return false;
        int offset = (int)header;
        if (compression == 3)
        {
            if (header == 40) offset += 12;
            if (data.Length < 52 || BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(40)) != 0x00FF0000 ||
                BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(44)) != 0x0000FF00 ||
                BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(48)) != 0x000000FF) return false;
        }
        // Palette entries are legal for true-color DIBs, but are never pixel data.
        uint colors = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(32));
        if (colors > 256) return false;
        offset = checked(offset + (int)colors * 4);
        int stride = checked(((width * bits + 31) / 32) * 4);
        if ((long)offset + (long)stride * height > data.Length) return false;
        bool alpha = bits == 32 && header >= 108 && BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(52)) == 0xFF000000;
        var pixels = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        {
            int row = offset + (signedHeight > 0 ? height - 1 - y : y) * stride;
            for (int x = 0; x < width; x++)
            {
                int source = row + x * (bits / 8), destination = (y * width + x) * 4;
                pixels[destination] = data[source]; pixels[destination + 1] = data[source + 1];
                pixels[destination + 2] = data[source + 2]; pixels[destination + 3] = alpha ? data[source + 3] : (byte)255;
            }
        }
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        png = Encode(bitmap);
        return png is not null;
    }

    internal static bool TryToDib(byte[] image, out byte[]? dib)
    {
        dib = null;
        if (!TryDecode(image, out var bitmap)) return false;
        int width = bitmap!.PixelWidth, height = bitmap.PixelHeight;
        dib = new byte[checked(124 + width * height * 4)];
        BinaryPrimitives.WriteUInt32LittleEndian(dib, 124);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), width);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), -height);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(14), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(16), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(20), (uint)(dib.Length - 124));
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(40), 0x00FF0000);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(44), 0x0000FF00);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(48), 0x000000FF);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(52), 0xFF000000);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(56), 0x73524742); // LCS_sRGB
        bitmap.CopyPixels(dib, width * 4, 124);
        return true;
    }
}
