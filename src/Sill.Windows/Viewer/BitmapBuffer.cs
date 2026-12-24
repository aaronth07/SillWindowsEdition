using System.Runtime.InteropServices;
using Windows.Storage.Streams;
using WinRT;

namespace Sill.Windows.Viewer;

// IBufferByteAccess keeps the pixel storage alive until the interface is released.
internal readonly unsafe ref struct BitmapBuffer
{
    private static readonly Guid byteAccessId = new("905a0fef-bc53-11df-8c49-001e4fc686da");
    private readonly nint access;
    internal nint Address { get; }
    internal Span<byte> Bytes { get; }

    internal BitmapBuffer(IBuffer pixels, int byteCount)
    {
        if (byteCount <= 0 || pixels.Length < byteCount) throw new InvalidOperationException("Incomplete video bitmap.");
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(((IWinRTObject)pixels).NativeObject.ThisPtr, in byteAccessId, out access));
        try
        {
            nint data = 0;
            var getBuffer = (delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)access)[3];
            Marshal.ThrowExceptionForHR(getBuffer(access, &data));
            if (data == 0) throw new InvalidOperationException("Windows returned an empty bitmap buffer.");
            Address = data;
            Bytes = new Span<byte>((void*)data, byteCount);
        }
        catch { Marshal.Release(access); throw; }
    }

    public void Dispose() => Marshal.Release(access);
}
