using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Graphics.Imaging;
using Windows.Security.Cryptography;
using Windows.Storage.Streams;

namespace Sill.Windows.Desktop;

// The catalog uses shell icons. Only the active video stream can supply preview pixels.
internal static class DesktopImages
{
    internal static byte[] ThumbnailPayload(uint id, byte[] jpeg)
    {
        var result = new byte[4 + jpeg.Length];
        BinaryPrimitives.WriteUInt32BigEndian(result, id);
        jpeg.CopyTo(result, 4);
        return result;
    }

    internal static byte[] IconPayload(string id, byte[] png)
    {
        var key = Encoding.UTF8.GetBytes(id);
        if (key.Length is 0 or > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(id));
        var result = new byte[2 + key.Length + png.Length];
        BinaryPrimitives.WriteUInt16BigEndian(result, (ushort)key.Length);
        key.CopyTo(result, 2);
        png.CopyTo(result, 2 + key.Length);
        return result;
    }

    internal static byte[] CursorPayload(float x, float y, float width, float height, byte[] png)
    {
        var result = new byte[16 + png.Length];
        BinaryPrimitives.WriteSingleBigEndian(result, x);
        BinaryPrimitives.WriteSingleBigEndian(result.AsSpan(4), y);
        BinaryPrimitives.WriteSingleBigEndian(result.AsSpan(8), width);
        BinaryPrimitives.WriteSingleBigEndian(result.AsSpan(12), height);
        png.CopyTo(result, 16);
        return result;
    }

    internal static async Task<byte[]?> ThumbnailAsync(byte[] pixels, int width, int height)
    {
        try
        {
            using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(CryptographicBuffer.CreateFromByteArray(pixels),
                BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Ignore);
            return await EncodeAsync(bitmap, BitmapEncoder.JpegEncoderId, (uint)width, (uint)height);
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or ArgumentException) { return null; }
    }

    internal static async Task<byte[]?> PackageIconAsync(global::Windows.ApplicationModel.Core.AppListEntry entry)
    {
        try
        {
            var logo = entry.DisplayInfo.GetLogo(new global::Windows.Foundation.Size(64, 64));
            using var stream = await logo.OpenReadAsync();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            return await EncodeAsync(bitmap, BitmapEncoder.PngEncoderId, 64, 64);
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }

    internal static async Task<byte[]?> FileIconAsync(string path)
    {
        try
        {
            var info = new SHFILEINFO();
            if (SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), 0x100) == 0 || info.Icon == 0) return null;
            try { return await DrawIconAsync(info.Icon, 64, 64); }
            finally { DestroyIcon(info.Icon); }
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception) { return null; }
    }

    internal static DesktopCursorSnapshot? CurrentCursor()
    {
        var cursor = new CURSORINFO { Size = (uint)Marshal.SizeOf<CURSORINFO>() };
        return GetCursorInfo(ref cursor) && cursor.Flags == 1 && cursor.Cursor != 0
            ? new(cursor.Cursor, new(cursor.X, cursor.Y)) : null;
    }

    internal static async Task<(DesktopCursorSnapshot Cursor, byte[] Payload, bool Standard)?> CursorAsync(nint previous,
        Func<DesktopCursorSnapshot, bool> canRead)
    {
        var cursor = CurrentCursor();
        // Inspect scope before reading any cursor bitmap, even when its handle is unchanged.
        // Position and handle must come from the same CURSORINFO snapshot.
        if (cursor is not { } snapshot || !DesktopCursorScope.ShouldRead(previous, snapshot, canRead) || !GetIconInfo(snapshot.Handle, out var info)) return null;
        try
        {
            if (GetObject(info.Color != 0 ? info.Color : info.Mask, Marshal.SizeOf<BITMAP>(), out var bitmap) == 0) return null;
            int width = bitmap.Width, height = info.Color != 0 ? bitmap.Height : bitmap.Height / 2;
            if (width is < 1 or > 256 || height is < 1 or > 256) return null;
            var png = await DrawIconAsync(snapshot.Handle, width, height);
            return png is null ? null : (snapshot, CursorPayload(info.HotspotX, info.HotspotY, width, height, png),
                DesktopCursorClass.IsStandard(snapshot.Handle));
        }
        finally { if (info.Color != 0) DeleteObject(info.Color); if (info.Mask != 0) DeleteObject(info.Mask); }
    }

    internal static async Task<byte[]?> DrawIconAsync(nint icon, int width, int height)
    {
        var header = new BITMAPINFO { Header = new BITMAPINFOHEADER { Size = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(), Width = width, Height = -height, Planes = 1, BitCount = 32 } };
        nint dc = CreateCompatibleDC(0);
        if (dc == 0) return null;
        nint dib = CreateDIBSection(dc, ref header, 0, out nint pixels, 0, 0);
        if (dib == 0) { DeleteDC(dc); return null; }
        nint old = SelectObject(dc, dib);
        try
        {
            byte[] black = new byte[width * height * 4];
            byte[] white = new byte[black.Length];
            for (int i = 0; i < black.Length; i += 4)
            {
                black[i + 3] = 255;
                white[i] = white[i + 1] = white[i + 2] = white[i + 3] = 255;
            }
            Marshal.Copy(black, 0, pixels, black.Length);
            if (!DrawIconEx(dc, 0, 0, icon, width, height, 0, 0, 3)) return null;
            Marshal.Copy(pixels, black, 0, black.Length);
            Marshal.Copy(white, 0, pixels, white.Length);
            if (!DrawIconEx(dc, 0, 0, icon, width, height, 0, 0, 3)) return null;
            Marshal.Copy(pixels, white, 0, white.Length);
            for (int i = 0; i < black.Length; i += 4)
            {
                int difference = Math.Max(Math.Abs(white[i] - black[i]), Math.Max(Math.Abs(white[i + 1] - black[i + 1]), Math.Abs(white[i + 2] - black[i + 2])));
                black[i + 3] = (byte)(255 - difference);
                for (int c = 0; c < 3; c++) black[i + c] = Math.Min(black[i + c], black[i + 3]);
            }
            using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(CryptographicBuffer.CreateFromByteArray(black), BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Premultiplied);
            return await EncodeAsync(bitmap, BitmapEncoder.PngEncoderId, (uint)width, (uint)height);
        }
        finally { SelectObject(dc, old); DeleteObject(dib); DeleteDC(dc); }
    }

    private static async Task<byte[]> EncodeAsync(SoftwareBitmap bitmap, Guid encoderId, uint width, uint height)
    {
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(encoderId, stream);
        encoder.SetSoftwareBitmap(bitmap);
        encoder.BitmapTransform.ScaledWidth = width;
        encoder.BitmapTransform.ScaledHeight = height;
        await encoder.FlushAsync();
        stream.Seek(0);
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)stream.Size);
        byte[] data = new byte[(int)stream.Size];
        reader.ReadBytes(data);
        return data;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct SHFILEINFO { public nint Icon; public int Index; public uint Attributes; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName; }
    [StructLayout(LayoutKind.Sequential)] private struct CURSORINFO { public uint Size, Flags; public nint Cursor; public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct ICONINFO { [MarshalAs(UnmanagedType.Bool)] public bool Icon; public uint HotspotX, HotspotY; public nint Mask, Color; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAP { public int Type, Width, Height, WidthBytes; public ushort Planes, BitsPixel; public nint Bits; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFOHEADER { public uint Size; public int Width, Height; public ushort Planes, BitCount; public uint Compression, SizeImage; public int XPelsPerMeter, YPelsPerMeter; public uint ClrUsed, ClrImportant; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFO { public BITMAPINFOHEADER Header; public uint Color; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern nint SHGetFileInfo(string path, uint attributes, ref SHFILEINFO info, uint size, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorInfo(ref CURSORINFO info);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetIconInfo(nint icon, out ICONINFO info);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DrawIconEx(nint dc, int x, int y, nint icon, int width, int height, uint step, nint brush, uint flags);
    [DllImport("gdi32.dll")] private static extern int GetObject(nint obj, int size, out BITMAP bitmap);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, ref BITMAPINFO info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteDC(nint dc);
}
