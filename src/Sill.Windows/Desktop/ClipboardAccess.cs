namespace Sill.Windows.Desktop;

internal interface IClipboardAccess
{
    uint SequenceNumber { get; }
    bool TryRead(out string? text);
    bool TryWrite(string text);
    bool TryReadImage(out byte[]? image) { image = null; return false; }
    bool TryWriteImage(byte[] image) => false;
    bool TryWriteImage(byte[] image, byte[] dib) => TryWriteImage(image);
}

internal sealed class WindowsHostClipboard(Func<nint> ownerWindow) : IClipboardAccess
{
    public uint SequenceNumber => DesktopClipboard.SequenceNumber;
    public bool TryRead(out string? text) => DesktopClipboard.TryRead(out text);
    public bool TryWrite(string text) => DesktopClipboard.TryWrite(text, ownerWindow());
    public bool TryReadImage(out byte[]? image) => DesktopClipboard.TryReadImage(out image);
    public bool TryWriteImage(byte[] image) => DesktopClipboard.TryWriteImage(image, ownerWindow());
    public bool TryWriteImage(byte[] image, byte[] dib) => DesktopClipboard.TryWritePreparedImage(image, dib, ownerWindow());
}
