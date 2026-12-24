using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Sill.Display;

internal sealed class SoftwareMonitor : IDisposable
{
    // Windows retains the module containing the completion function. A CLR
    // delegate has no owning DLL. Pass it as context to the native callback.
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("Sill.Display.Native.dll", ExactSpelling = true)]
    private static extern IntPtr SillDeviceCallback();
    internal static IntPtr NativeCallback { get; } = SillDeviceCallback();
    private const uint Removable = 0x01;
    private const uint SilentInstall = 0x02;
    private const uint DriverRequired = 0x08;
    private const string HardwareIdList = "MttVDD\0\0";
    internal int StartResult { get; private set; }
    internal int CallbackResult { get; private set; }
    private readonly TaskCompletionSource<string?> enumeration =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CreateCallback callback;
    private IntPtr handle;

    internal SoftwareMonitor()
    {
        // PnP can invoke the callback before SwDeviceCreate returns.
        callback = OnCreated;
        var info = new CreateInfo
        {
            Size = Marshal.SizeOf<CreateInfo>(),
            InstanceId = "Monitor",
            HardwareIds = HardwareIdList,
            CompatibleIds = HardwareIdList,
            // Give the temporary adapter its own container, as in the Windows
            // indirect display sample. It must not share the root device's lifetime.
            Capabilities = Removable | DriverRequired | SilentInstall,
            Description = "Sill Virtual Display"
        };

        // Keep the default SWDeviceLifetimeHandle for every lease.
        StartResult = SwDeviceCreate("SillDisplay", @"HTREE\ROOT\0", ref info, 0,
            IntPtr.Zero, NativeCallback, callback, out var device);
        if (StartResult < 0 || device == IntPtr.Zero)
            enumeration.TrySetResult(null);
        else
            handle = device;
    }

    internal Task<string?> InstanceId => enumeration.Task;

    private void OnCreated(IntPtr device, int result, IntPtr context, string? id)
    {
        CallbackResult = result;
        enumeration.TrySetResult(result >= 0 ? id : null);
    }

    public void Dispose()
    {
        var device = Interlocked.Exchange(ref handle, IntPtr.Zero);
        if (device != IntPtr.Zero)
            SwDeviceClose(device);
        // SwDeviceClose synchronizes with the callback, even on timeout.
        GC.KeepAlive(callback);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CreateInfo
    {
        internal int Size;
        internal string InstanceId;
        internal string HardwareIds;
        internal string CompatibleIds;
        internal IntPtr ContainerId;
        internal uint Capabilities;
        internal string Description;
        internal IntPtr Location;
        internal IntPtr SecurityDescriptor;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)]
    private delegate void CreateCallback(IntPtr device, int result, IntPtr context, string? id);

    [DllImport("cfgmgr32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SwDeviceCreate(string enumerator, string parent,
        [In] ref CreateInfo info, uint propertyCount, IntPtr properties,
        IntPtr callback, CreateCallback context, out IntPtr device);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern void SwDeviceClose(IntPtr device);
}
