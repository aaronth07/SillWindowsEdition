using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Sill.Windows.Desktop;

/// <summary>One Windows synthetic pointer. Creation never injects a pointer.</summary>
internal abstract class SyntheticPointerDevice<T> : IDisposable where T : struct
{
    private readonly ISyntheticPointerApi api;
    private SyntheticPointerHandle? device;
    private Rectangle? activeScreen;
    private bool disposed;
    internal int LastError { get; private set; }

    protected SyntheticPointerDevice(ISyntheticPointerApi api)
    {
        this.api = api;
        CreateDevice();
    }

    private void CreateDevice()
    {
        nint value = api.Create(out int error);
        device = new(value, api);
        LastError = error;
    }

    public bool IsSupported => !disposed && device is { IsInvalid: false, IsClosed: false };

    protected abstract PointerNative.PointerTypeInfo Packet(T sample, Point origin);

    protected bool Send(T sample, Point position)
    {
        if (!IsSupported) return false;
        if (!api.TryGetVirtualScreen(out var screen) || activeScreen is { } previous && previous != screen ||
            position.X < screen.Left || position.Y < screen.Top ||
            position.X >= (long)screen.Left + screen.Width || position.Y >= (long)screen.Top + screen.Height)
        {
            LastError = 87; // ERROR_INVALID_PARAMETER
            device!.Dispose();
            return false;
        }
        var native = Packet(sample, screen.Location);
        // Use Windows timestamps. A device's elapsed stroke clock cannot be used directly as
        // a system timestamp, and batched samples can arrive after that clock's original time.
        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (api.Inject(device!, in native, out int error)) { activeScreen = screen; LastError = 0; return true; }
            LastError = error;
            if (LastError != 21 || attempt == 3) break; // ERROR_NOT_READY can occur within one 0.1 ms interval.
            long start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < .15) Thread.SpinWait(32);
        }
        // Retire a failed device to ensure Windows never retains a contact.
        device!.Dispose();
        return false;
    }

    public void Reset()
    {
        device?.Dispose();
        device = null;
        activeScreen = null;
        if (!disposed) CreateDevice();
    }

    public void Dispose() { disposed = true; device?.Dispose(); }
}

internal sealed class WindowsRemotePenSink(ISyntheticPointerApi? api = null)
    : SyntheticPointerDevice<RemotePenEvent>(api ?? new WindowsPointerApi(PointerNative.Pen)), IRemotePenSink
{
    public bool Inject(RemotePenEvent sample) => Send(sample, sample.Position);
    protected override PointerNative.PointerTypeInfo Packet(RemotePenEvent sample, Point origin) => CreateNative(sample, origin);

    // Source guards use global desktop coordinates. The synthetic injection API instead takes
    // pixels relative to the virtual screen's top-left, which can precede the primary monitor.
    internal static PointerNative.PointerTypeInfo CreateNative(RemotePenEvent sample, Point virtualOrigin = default) => new()
    {
        Type = 3,
        Data = new()
        {
            Pen = new()
            {
                Pointer = new()
                {
                    Type = 3, Id = 1, Flags = sample.Flags,
                    PixelLocation = new() { X = sample.Position.X - virtualOrigin.X, Y = sample.Position.Y - virtualOrigin.Y },
                    PixelLocationRaw = new() { X = sample.Position.X - virtualOrigin.X, Y = sample.Position.Y - virtualOrigin.Y }
                },
                Mask = sample.Mask, Pressure = sample.Pressure, TiltX = sample.TiltX, TiltY = sample.TiltY
            }
        }
    };

}

internal sealed class SyntheticPointerHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    private readonly ISyntheticPointerApi api;
    internal SyntheticPointerHandle(nint value, ISyntheticPointerApi api) : base(true) { this.api = api; SetHandle(value); }
    protected override bool ReleaseHandle() { api.Destroy(handle); return true; }
}

internal interface ISyntheticPointerApi
{
    nint Create(out int error);
    bool TryGetVirtualScreen(out Rectangle bounds);
    bool Inject(SyntheticPointerHandle device, in PointerNative.PointerTypeInfo sample, out int error);
    void Destroy(nint device);
}

internal sealed class WindowsPointerApi(uint type) : ISyntheticPointerApi
{
    public bool TryGetVirtualScreen(out Rectangle bounds)
    {
        bounds = new(PointerNative.GetSystemMetrics(76), PointerNative.GetSystemMetrics(77),
            PointerNative.GetSystemMetrics(78), PointerNative.GetSystemMetrics(79));
        return bounds.Width > 0 && bounds.Height > 0;
    }

    public nint Create(out int error)
    {
        error = 120; // ERROR_CALL_NOT_IMPLEMENTED
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) return 0;
        try
        {
            // The Sill input stream describes a single pointer. Suppress system feedback.
            nint handle = PointerNative.CreateSyntheticPointerDevice(type, 1, 3);
            error = handle == 0 ? Marshal.GetLastWin32Error() : 0;
            return handle;
        }
        catch (Exception failure) when (failure is EntryPointNotFoundException or DllNotFoundException or BadImageFormatException)
        {
            return 0;
        }
    }

    public bool Inject(SyntheticPointerHandle device, in PointerNative.PointerTypeInfo sample, out int error)
    {
        try
        {
            bool result = PointerNative.InjectSyntheticPointerInput(device, in sample, 1);
            error = result ? 0 : Marshal.GetLastWin32Error();
            return result;
        }
        catch (Exception failure) when (failure is EntryPointNotFoundException or DllNotFoundException or BadImageFormatException)
        {
            error = 120;
            return false;
        }
    }

    public void Destroy(nint device) => PointerNative.DestroySyntheticPointerDevice(device);
}

internal static class PointerNative
{
    internal const uint Touch = 2, Pen = 3;
    // Keep the full native union, including POINTER_TOUCH_INFO, even for PT_PEN. Its larger
    // size determines POINTER_TYPE_INFO's ABI and must not be replaced with a pen-only union.
    [StructLayout(LayoutKind.Sequential)]
    internal struct PointerTypeInfo { public uint Type; public PointerUnion Data; }
    [StructLayout(LayoutKind.Explicit)]
    internal struct PointerUnion
    {
        [FieldOffset(0)] public PointerPenInfo Pen;
        [FieldOffset(0)] public PointerTouchInfo Touch;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct PointerInfo
    {
        public uint Type, Id, FrameId, Flags;
        public nint SourceDevice, TargetWindow;
        public Native.POINT PixelLocation, HimetricLocation, PixelLocationRaw, HimetricLocationRaw;
        public uint Time, HistoryCount;
        public int InputData;
        public uint KeyStates;
        public ulong PerformanceCount;
        public uint ButtonChangeType;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct PointerPenInfo
    {
        public PointerInfo Pointer;
        public uint Flags, Mask, Pressure, Rotation;
        public int TiltX, TiltY;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct PointerTouchInfo
    {
        public PointerInfo Pointer;
        public uint Flags, Mask;
        public Native.RECT Contact, ContactRaw;
        public uint Orientation, Pressure;
    }
    [DllImport("user32.dll", SetLastError = true)]
    internal static extern nint CreateSyntheticPointerDevice(uint type, uint maxCount, uint mode);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool InjectSyntheticPointerInput(SyntheticPointerHandle device, in PointerTypeInfo pointerInfo, uint count);
    [DllImport("user32.dll")]
    internal static extern void DestroySyntheticPointerDevice(nint device);
    [DllImport("user32.dll")]
    internal static extern int GetSystemMetrics(int index);
}
