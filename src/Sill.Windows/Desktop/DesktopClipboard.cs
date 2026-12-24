using System.Runtime.InteropServices;
using System.Text;

namespace Sill.Windows.Desktop;

/// <summary>Text and image clipboard access for an explicitly enabled and subscribed session.</summary>
public static class DesktopClipboard
{
    public const int MaxTextBytes = 256 * 1024;
    public static uint SequenceNumber => Native.GetClipboardSequenceNumber();
    public static bool IsValidText(string? text) => !string.IsNullOrEmpty(text) && text.IndexOf('\0') < 0 && Encoding.UTF8.GetByteCount(text) <= MaxTextBytes;

    public static bool TryRead(out string? text)
    {
        text = null;
        if (!Open()) return false;
        try
        {
            if (!DesktopSession.IsAvailable || Protected()) return false;
            nint handle = Native.GetClipboardData(13);
            if (handle == 0) return false;
            nuint size = Native.GlobalSize(handle);
            if (size < 2 || size > MaxTextBytes * 2u + 2u) return false;
            nint memory = Native.GlobalLock(handle);
            if (memory == 0) return false;
            try
            {
                int chars = checked((int)(size / 2));
                var buffer = new char[chars];
                Marshal.Copy(memory, buffer, 0, chars);
                int terminator = Array.IndexOf(buffer, '\0');
                if (terminator < 0) return false;
                string value = new(buffer, 0, terminator);
                if (!IsValidText(value)) return false;
                text = value; return true;
            }
            finally { Native.GlobalUnlock(handle); }
        }
        finally { Native.CloseClipboard(); }
    }

    public static bool TryWrite(string text, nint ownerWindow)
    {
        if (!IsValidText(text) || ownerWindow == 0 || !Native.IsWindow(ownerWindow)) return false;
        Native.GetWindowThreadProcessId(ownerWindow, out var ownerPid);
        if (ownerPid != Environment.ProcessId || !Open(ownerWindow)) return false;
        nint allocation = 0;
        try
        {
            if (!DesktopSession.IsAvailable) return false;
            byte[] bytes = Encoding.Unicode.GetBytes(text + '\0');
            allocation = Native.GlobalAlloc(0x0002, (nuint)bytes.Length);
            if (allocation == 0) return false;
            nint memory = Native.GlobalLock(allocation);
            if (memory == 0) return false;
            try { Marshal.Copy(bytes, 0, memory, bytes.Length); }
            finally { Native.GlobalUnlock(allocation); }
            if (!Native.EmptyClipboard()) return false;
            if (Native.SetClipboardData(13, allocation) == 0) return false;
            allocation = 0; // The system owns the allocation after SetClipboardData succeeds.
            return true;
        }
        finally { if (allocation != 0) Native.GlobalFree(allocation); Native.CloseClipboard(); }
    }

    public static bool TryReadImage(out byte[]? image, int limit = ClipboardImage.MaxBytes)
    {
        image = null;
        byte[]? encoded = null, dibV5 = null, dib = null;
        if (!Open()) return false;
        try
        {
            if (!DesktopSession.IsAvailable || Protected()) return false;
            uint png = Native.RegisterClipboardFormat("PNG");
            if (png != 0) TryReadBytes(png, ClipboardImage.MaxBytes, out encoded);
            TryReadBytes(17, ClipboardImage.MaxBitmapBytes, out dibV5);
            TryReadBytes(8, ClipboardImage.MaxBitmapBytes, out dib);
        }
        finally { Native.CloseClipboard(); }

        if (encoded is not null && (image = ClipboardImage.Fit(encoded, limit)) is not null) return true;
        foreach (var bitmap in new[] { dibV5, dib })
            if (bitmap is not null && ClipboardImage.TryFromDib(bitmap, out var converted))
            {
                image = converted!.Length <= limit ? converted : ClipboardImage.Fit(converted, limit);
                if (image is not null) return true;
            }
        return false;
    }

    private static bool TryReadBytes(uint format, int cap, out byte[]? bytes)
    {
        bytes = null;
        nint handle = Native.GetClipboardData(format);
        if (handle == 0) return false;
        nuint size = Native.GlobalSize(handle);
        if (size == 0 || size > (nuint)cap) return false;
        nint memory = Native.GlobalLock(handle);
        if (memory == 0) return false;
        try
        {
            bytes = new byte[(int)size];
            Marshal.Copy(memory, bytes, 0, bytes.Length);
            return true;
        }
        finally { Native.GlobalUnlock(handle); }
    }

    public static bool TryWriteImage(byte[] image, nint ownerWindow)
        => ClipboardImage.TryToDib(image, out var dib) && TryWritePreparedImage(image, dib!, ownerWindow);

    internal static bool TryWritePreparedImage(byte[] image, byte[] dib, nint ownerWindow)
    {
        if (ownerWindow == 0 || !Native.IsWindow(ownerWindow)) return false;
        Native.GetWindowThreadProcessId(ownerWindow, out var ownerPid);
        if (ownerPid != Environment.ProcessId) return false;
        uint png = Native.RegisterClipboardFormat("PNG");
        if (png == 0) return false;
        // Both allocations are prepared before replacing the clipboard contents.
        nint encoded = Allocate(image), bitmap = Allocate(dib!);
        try
        {
            if (encoded == 0 || bitmap == 0 || !Open(ownerWindow)) return false;
            try
            {
                if (!DesktopSession.IsAvailable || !Native.EmptyClipboard()) return false;
                bool written = false;
                // A JPEG is decoded into the portable DIB, rather than mislabeled as PNG.
                if (image.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71 }) && Native.SetClipboardData(png, encoded) != 0)
                { encoded = 0; written = true; }
                if (Native.SetClipboardData(17, bitmap) != 0) { bitmap = 0; written = true; }
                return written;
            }
            finally { Native.CloseClipboard(); }
        }
        finally
        {
            if (encoded != 0) Native.GlobalFree(encoded);
            if (bitmap != 0) Native.GlobalFree(bitmap);
        }
    }

    private static nint Allocate(byte[] data)
    {
        nint handle = Native.GlobalAlloc(0x0002, (nuint)data.Length);
        if (handle == 0) return 0;
        nint memory = Native.GlobalLock(handle);
        if (memory == 0) { Native.GlobalFree(handle); return 0; }
        try { Marshal.Copy(data, 0, memory, data.Length); }
        finally { Native.GlobalUnlock(handle); }
        return handle;
    }

    private static bool Open(nint ownerWindow = 0)
    {
        if (!DesktopSession.IsAvailable) return false;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (Native.OpenClipboard(ownerWindow)) return true;
            if (attempt < 3) Thread.Sleep(20);
        }
        return false;
    }
    private static bool Protected()
    {
        foreach (string name in new[] { "Clipboard Viewer Ignore", "ExcludeClipboardContentFromMonitorProcessing", "Password Manager Clipboard" })
        {
            uint format = Native.RegisterClipboardFormat(name);
            if (format == 0 || Native.IsClipboardFormatAvailable(format)) return true;
        }
        foreach (string name in new[] { "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" })
        {
            uint format = Native.RegisterClipboardFormat(name);
            if (format == 0) return true;
            if (!Native.IsClipboardFormatAvailable(format)) continue;
            var handle = Native.GetClipboardData(format);
            if (handle == 0 || Native.GlobalSize(handle) < 4) return true;
            nint memory = Native.GlobalLock(handle);
            if (memory == 0) return true;
            try { if (Marshal.ReadInt32(memory) == 0) return true; }
            finally { Native.GlobalUnlock(handle); }
        }
        return false;
    }
}

internal static partial class Native
{
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool CloseClipboard();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool EmptyClipboard();
    [DllImport("user32.dll")] internal static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll")] internal static extern nint SetClipboardData(uint format, nint memory);
    [DllImport("user32.dll")] internal static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern uint RegisterClipboardFormat(string name);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("kernel32.dll")] internal static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll")] internal static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GlobalUnlock(nint memory);
    [DllImport("kernel32.dll")] internal static extern nint GlobalFree(nint memory);
    [DllImport("kernel32.dll")] internal static extern nuint GlobalSize(nint memory);
}



