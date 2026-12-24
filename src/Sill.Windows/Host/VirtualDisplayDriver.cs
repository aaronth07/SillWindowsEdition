using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using Sill.Windows.Desktop;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Sill.Windows.Host;

// ABI contract: SudoMaker/SudoVDA Common/Include/sudovda-ioctl.h, protocol 0.2.1.
// Probe uses only version/watchdog queries. Creation is an explicit session action.
internal sealed class VirtualDisplayDriver : IVirtualDisplayBackend
{
    private static readonly Guid InterfaceId = new("e5bcc234-1e0c-418a-a0d4-ef8b7501414d");
    private readonly SafeFileHandle handle;
    private Guid? owned;
    private DisplayBinding? binding;
    private readonly DesktopCatalog catalog = new();
    internal string DevicePath { get; }
    internal (long Adapter, uint Target)? OwnedTarget { get; private set; }
    public int WatchdogMilliseconds { get; }
    public VirtualDisplayMode? ActivatedMode { get; private set; }

    private VirtualDisplayDriver(SafeFileHandle handle, string devicePath)
    {
        this.handle = handle;
        DevicePath = devicePath;
        byte[] version = Call(0x2223fc, [], 4);
        if (!Compatible(version)) throw new InvalidOperationException("A compatible SudoVDA protocol 0.2.1 driver is required.");
        byte[] watchdog = Call(0x22200c, [], 8);
        uint seconds = BinaryPrimitives.ReadUInt32LittleEndian(watchdog);
        WatchdogMilliseconds = seconds == 0 ? int.MaxValue : (int)Math.Clamp(seconds * 1000L / 3, 100, 1000);
    }

    internal static bool Compatible(ReadOnlySpan<byte> version) => version.Length == 4 && version[0] == 0 && version[1] == 2 && version[2] == 1;

    internal static (bool Available, string Note) Probe()
    {
        try
        {
            using var driver = Open();
            return (true, "Sill places the virtual display to the right of your monitors.");
        }
        catch (Exception error) when (error is IOException or Win32Exception or InvalidOperationException)
        { return (false, "Virtual desktop requires an installed, accessible SudoVDA protocol 0.2.1 driver. Physical display sharing is available."); }
    }

    internal static VirtualDisplayDriver Open()
    {
        if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("Virtual displays require Windows.");
        Guid iid = InterfaceId;
        if (CM_Get_Device_Interface_List_SizeW(out uint length, ref iid, null, 0) != 0 || length < 2 || length > 32768)
            throw new IOException("The virtual display driver is unavailable.");
        char[] names = new char[length];
        if (CM_Get_Device_Interface_ListW(ref iid, null, names, length, 0) != 0)
            throw new IOException("The virtual display driver is unavailable.");
        foreach (string path in new string(names).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var handle = CreateFileW(path, 0xc0000000, 3, 0, 3, 0, 0);
            if (handle.IsInvalid) { handle.Dispose(); continue; }
            try { return new(handle, path); }
            catch (Exception error) when (error is IOException or Win32Exception or InvalidOperationException) { handle.Dispose(); }
        }
        throw new IOException("The virtual display driver is unavailable.");
    }

    internal static byte[] AddRequest(Guid owner, VirtualDisplayMode mode)
    {
        mode.Validate();
        byte[] request = new byte[56];
        BinaryPrimitives.WriteInt32LittleEndian(request, mode.Width);
        BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(4), mode.Height);
        BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(8), mode.Fps * 1000);
        owner.TryWriteBytes(request.AsSpan(12));
        Encoding.ASCII.GetBytes("Sill display").CopyTo(request, 28);
        Encoding.ASCII.GetBytes(owner.ToString("N")[..13]).CopyTo(request, 42);
        return request;
    }

    public async Task<string> AddAsync(Guid owner, VirtualDisplayMode mode, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        mode.Validate();
        if (owner == Guid.Empty) throw new ArgumentException("An owned monitor identifier is required.", nameof(owner));
        if (owned != null) throw new InvalidOperationException("This session already owns a virtual display.");
        var existing = catalog.Displays();
        // Set ownership before ADD so partial driver failures can only clean up this identifier.
        owned = owner;
        byte[] output = Call(0x222000, AddRequest(owner, mode), 12);
        long adapter = BinaryPrimitives.ReadInt64LittleEndian(output);
        uint target = BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(8));
        OwnedTarget = (adapter, target);
        string? ResolveOwned()
        {
            if (owned != owner || OwnedTarget != (adapter, target))
                throw new InvalidOperationException("The virtual display is no longer owned by this session.");
            var found = FindBinding(adapter, target);
            if (found is null) return null;
            if (binding is null)
            {
                if (!NewOutput(existing, catalog.Displays(), found.Name)) return null;
                binding = found;
            }
            return binding.RequireSame(found);
        }

        bool applied = false;
        int ApplyMode(string source, byte[] request, uint flags)
        {
            int result = ApplyAtEdge(source, request, flags, mode.Height, ResolveOwned);
            if (flags == 0 && result == 0) applied = true;
            return result;
        }
        string name = await ActivateOwnedModeAsync(mode, ResolveOwned, ReadMode, ApplyMode, Ping, token).ConfigureAwait(false);
        if (ResolveOwned() != name || ReadMode(name, -1) is not { } current || UsableMode(current) is not { } actual)
            throw new IOException("Windows did not confirm the active virtual display.");
        ActivatedMode = actual;
        // Windows often selects the requested mode during plug-in. Avoid a second
        // mode change if the output is already in the desired position.
        if (!applied && RightEdgePosition(catalog.Displays(), name, actual.Height) is not null)
        {
            byte[] position = new byte[220];
            BinaryPrimitives.WriteUInt16LittleEndian(position.AsSpan(68), 220);
            if (ApplyAtEdge(name, position, 2, actual.Height, ResolveOwned) == 0)
                _ = ApplyAtEdge(name, position, 0, actual.Height, ResolveOwned);
        }
        VerifyActive(owner);
        if (!NewOutput(existing, catalog.Displays(), name))
            throw new IOException("The original monitor layout changed while connecting the Sill display. Check Windows Display settings and retry.");
        return name;
    }

    internal static bool SameSource(string left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    internal static bool NewOutput(IReadOnlyList<DesktopDisplay> before, IReadOnlyList<DesktopDisplay> after, string name) =>
        !before.Any(d => SameSource(d.Id, name)) && Independent(after, name) &&
        before.All(d => after.Any(a => SameSource(d.Id, a.Id) && d.Bounds == a.Bounds && d.Primary == a.Primary));

    internal static bool Independent(IReadOnlyList<DesktopDisplay> layout, string name)
    {
        var current = layout.FirstOrDefault(d => SameSource(d.Id, name));
        return current is not null && (!current.Primary || layout.Count == 1) &&
            layout.All(d => ReferenceEquals(d, current) ||
                (!SameSource(d.Id, name) && !d.Bounds.IntersectsWith(current.Bounds)));
    }

    private int ApplyAtEdge(string source, byte[] request, uint flags, int height, Func<string?> resolve)
    {
        var layout = catalog.Displays();
        if (!Independent(layout, source))
            throw new IOException("Make another monitor primary and extend the Sill display in Windows Display settings.");
        var position = RightEdgePosition(layout, source, height);
        if (flags == 2)
        {
            if (position is { } point) SetPosition(request, point);
            if (BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(72)) == 0) return -2;
        }
        else if (position != RequestedPosition(request))
            throw new IOException("The monitor layout changed during the display test. Retry virtual display sharing.");
        if (!SameSource(source, resolve())) throw new IOException(DisplayBinding.Unavailable);
        return ChangeMode(source, request, flags);
    }

    internal static Point? RequestedPosition(byte[] request) =>
        (BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(72)) & 0x20) == 0 ? null :
            new Point(BinaryPrimitives.ReadInt32LittleEndian(request.AsSpan(76)),
                BinaryPrimitives.ReadInt32LittleEndian(request.AsSpan(80)));

    internal static Point? RightEdgePosition(IReadOnlyList<DesktopDisplay> displays, string owned, int height)
    {
        var current = displays.FirstOrDefault(d => string.Equals(d.Id, owned, StringComparison.OrdinalIgnoreCase));
        if (current is null || current.Primary || displays.Count < 2) return null;
        // Among monitors at the outer right edge, prefer the lowest. Align centers
        // to leave a shared edge instead of joining two corners.
        var anchor = displays.Where(d => d != current).OrderByDescending(d => d.Bounds.Right)
            .ThenByDescending(d => d.Bounds.Bottom).First().Bounds;
        var point = new Point(anchor.Right, anchor.Top + (anchor.Height - height) / 2);
        return current.Bounds.Location == point ? null : point;
    }

    internal static void SetPosition(byte[] request, Point point)
    {
        uint fields = BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(72));
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(72), fields | 0x20); // DM_POSITION
        BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(76), point.X);
        BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(80), point.Y);
    }

    internal static byte[] ModeRequest(VirtualDisplayMode mode)
    {
        mode.Validate();
        byte[] request = new byte[220];
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(68), 220);
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(72), 0x00580000);
        BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(172), mode.Width);
        BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(176), mode.Height);
        BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(184), mode.Fps);
        return request;
    }

    // A failed mode probe permits the caller to recreate the owned output. Other
    // failures are surfaced so an uncertain change is never silently retried.
    public async Task<bool> TryChangeModeAsync(Guid owner, VirtualDisplayMode mode, CancellationToken token)
    {
        mode.Validate();
        string Resolve() => RequireSource(owner);
        int Apply(string source, byte[] request, uint flags) =>
            ApplyAtEdge(source, request, flags, mode.Height, Resolve);
        if (!await ChangeOwnedModeAsync(mode, Resolve, ReadMode, Apply, Ping, token).ConfigureAwait(false)) return false;
        ActivatedMode = mode;
        VerifyActive(owner);
        return true;
    }

    private string RequireSource(Guid owner)
    {
        if (owned != owner || OwnedTarget is not { } target || binding is null)
            throw new IOException(DisplayBinding.Unavailable);
        return binding.RequireSame(FindBinding(target.Adapter, target.Target));
    }

    public void VerifyOutput(Guid owner)
    {
        // StreamHost blocks capture on a secure desktop, where Windows can
        // temporarily deny display queries. Recheck when the session returns.
        if (DesktopSession.IsAvailable) VerifyActive(owner);
    }

    private void VerifyActive(Guid owner)
    {
        string source = RequireSource(owner);
        if (!Independent(catalog.Displays(), source))
            throw new IOException(DisplayBinding.Unavailable);
        if (ActivatedMode is not { } expected || ReadMode(source, -1) is not { } current || !ModeMatches(current, expected))
            throw new IOException("Windows changed the virtual display mode. Restart virtual display sharing.");
    }

    internal static async Task<bool> ChangeOwnedModeAsync(VirtualDisplayMode mode, Func<string?> resolve,
        Func<string, int, byte[]?> read, Func<string, byte[], uint, int> change, Action ping,
        CancellationToken token, int attempts = 30, int delayMilliseconds = 100) =>
        (await SetOwnedModeAsync(mode, resolve, read, change, ping, token, false, attempts, delayMilliseconds)
            .ConfigureAwait(false)).Success;

    internal static async Task<string> ActivateOwnedModeAsync(VirtualDisplayMode mode, Func<string?> resolve,
        Func<string, int, byte[]?> read, Func<string, byte[], uint, int> change, Action ping,
        CancellationToken token, int attempts = 60, int delayMilliseconds = 100)
    {
        var result = await SetOwnedModeAsync(mode, resolve, read, change, ping, token, true, attempts, delayMilliseconds)
            .ConfigureAwait(false);
        return result.Source!;
    }

    private static async Task<(bool Success, string? Source)> SetOwnedModeAsync(VirtualDisplayMode mode,
        Func<string?> resolve, Func<string, int, byte[]?> read, Func<string, byte[], uint, int> change,
        Action ping, CancellationToken token, bool waitForAvailability, int attempts, int delayMilliseconds)
    {
        mode.Validate();
        string Source(string expected)
        {
            token.ThrowIfCancellationRequested();
            string? source = resolve();
            if (!string.Equals(source, expected, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The owned virtual display is unavailable or its source changed.");
            return expected;
        }

        int usableReadings = 0;
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            string? name = resolve();
            if (name is not null)
            {
                byte[]? current = read(Source(name), -1);
                if (current is not null && ModeMatches(current, mode)) return (true, Source(name));
                if (current is not null)
                {
                    // Keep the independently verified output if Windows only offers a different usable mode.
                    if (waitForAvailability && UsableMode(current) is not null &&
                        (attempt == attempts - 1 || ++usableReadings >= 5))
                        return (true, Source(name));
                    bool advertised = false;
                    bool hasModes = false;
                    Source(name);
                    var watchdog = Stopwatch.StartNew();
                    for (int index = 0; index < 4096; index++)
                    {
                        token.ThrowIfCancellationRequested();
                        if (watchdog.ElapsedMilliseconds >= 50) { ping(); watchdog.Restart(); }
                        byte[]? candidate = read(name, index);
                        if (candidate is null) break;
                        hasModes = true;
                        if (ModeMatches(candidate, mode)) { advertised = true; break; }
                        if (index == 4095) throw new IOException("The owned virtual display mode list is too large.");
                    }
                    Source(name);
                    if (advertised)
                    {
                        byte[] request = ModeRequest(mode);
                        int result = change(Source(name), request, 2); // CDS_TEST
                        if (result == -2 && !waitForAvailability) return (false, null);
                        if (result != 0 && result != -2)
                            throw new IOException($"The virtual display mode test failed (Windows result {result}).");
                        if (result == 0)
                        {
                            result = change(Source(name), request, 0);
                            if (result != 0) throw new IOException($"The virtual display mode change failed (Windows result {result}).");
                            for (int poll = 0; poll < attempts; poll++)
                            {
                                byte[]? actual = read(Source(name), -1);
                                if (actual is not null && ModeMatches(actual, mode)) return (true, Source(name));
                                ping();
                                await Task.Delay(delayMilliseconds, token).ConfigureAwait(false);
                            }
                            throw new IOException("The virtual display mode change could not be confirmed.");
                        }
                    }
                    else if (!waitForAvailability)
                    {
                        if (!hasModes) throw new IOException("The owned virtual display modes are unavailable.");
                        return (false, null);
                    }
                }
                else if (!waitForAvailability) throw new IOException("The owned virtual display mode is unavailable.");
            }
            else if (!waitForAvailability) throw new IOException("The owned virtual display is unavailable or its source changed.");
            ping();
            await Task.Delay(delayMilliseconds, token).ConfigureAwait(false);
        }
        throw new DisplayActivationException();
    }

    private static VirtualDisplayMode? UsableMode(byte[] settings)
    {
        if (settings.Length < 188 || (BinaryPrimitives.ReadUInt32LittleEndian(settings.AsSpan(72)) & 0x00580000) != 0x00580000)
            return null;
        int width = BinaryPrimitives.ReadInt32LittleEndian(settings.AsSpan(172));
        int height = BinaryPrimitives.ReadInt32LittleEndian(settings.AsSpan(176));
        int hz = BinaryPrimitives.ReadInt32LittleEndian(settings.AsSpan(184));
        if (width is < 640 or > 4096 || height is < 480 or > 4096 || hz is < 24 or > 500) return null;
        return new(width, height, hz);
    }

    internal static bool ModeMatches(byte[] settings, VirtualDisplayMode mode) =>
        UsableMode(settings) is { } actual && actual.Width == mode.Width && actual.Height == mode.Height &&
        mode.Fps - actual.Fps is 0 or 1;

    private static byte[]? ReadMode(string name, int index) => Native.ReadDisplayMode(name, index);

    private static int ChangeMode(string name, byte[] mode, uint flags) =>
        ChangeDisplaySettingsExW(name, mode, 0, flags, 0);

    public void Remove(Guid owner)
    {
        if (owned != owner) return;
        try { Call(0x222004, owner.ToByteArray(), 0); }
        // The driver watchdog can remove this output before session cleanup runs.
        catch (Win32Exception error) when (error.NativeErrorCode == 1168) { }
        owned = null;
        ActivatedMode = null;
        OwnedTarget = null;
        binding = null;
    }

    public void Ping() { if (owned != null && WatchdogMilliseconds != int.MaxValue) Call(0x222220, [], 0); }
    public void Dispose() => handle.Dispose();

    private byte[] Call(uint code, byte[] input, int outputSize)
    {
        byte[] output = new byte[outputSize];
        if (!DeviceIoControl(handle, code, input, (uint)input.Length, output, (uint)output.Length, out uint read, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "The virtual display driver request failed.");
        if (read != output.Length) throw new IOException("The virtual display driver returned an incompatible response.");
        return output;
    }

    private static DisplayBinding? FindBinding(long adapter, uint target)
    {
        const uint activePaths = 2;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            int error = GetDisplayConfigBufferSizes(activePaths, out uint paths, out uint modes);
            if (error != 0 || paths is 0 or > 256 || modes > 1024) return null;
            byte[] pathBytes = new byte[paths * 72], modeBytes = new byte[modes * 64];
            error = QueryDisplayConfig(activePaths, ref paths, pathBytes, ref modes, modeBytes, 0);
            if (error == 122) continue; // A plug or unplug invalidated the size estimate.
            if (error != 0) return null;
            return DisplayBinding.Resolve(pathBytes.AsSpan(0, (int)paths * 72), adapter, target, DisplayConfigGetDeviceInfo);
        }
        return null;
    }

    // DISPLAYCONFIG_PATH_INFO is 72 bytes. Match both driver identifiers and require an
    // independent source so a cloned physical output cannot become a staging surface.
    internal static byte[]? SourceNameRequest(ReadOnlySpan<byte> paths, long adapter, uint target)
    {
        if (paths.Length % 72 != 0) return null;
        for (int index = 0; index < paths.Length / 72; index++)
        {
            var path = paths.Slice(index * 72, 72);
            if (BinaryPrimitives.ReadInt64LittleEndian(path[20..]) != adapter || BinaryPrimitives.ReadUInt32LittleEndian(path[28..]) != target) continue;
            for (int other = 0; other < paths.Length / 72; other++)
                if (other != index && (paths.Slice(other * 72, 12).SequenceEqual(path[..12]) ||
                    paths.Slice(other * 72 + 20, 12).SequenceEqual(path.Slice(20, 12)))) return null;
            byte[] name = new byte[84];
            BinaryPrimitives.WriteUInt32LittleEndian(name, 1);
            BinaryPrimitives.WriteInt32LittleEndian(name.AsSpan(4), name.Length);
            path[..12].CopyTo(name.AsSpan(8));
            return name;
        }
        return null;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int CM_Get_Device_Interface_List_SizeW(out uint size, ref Guid guid, string? id, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int CM_Get_Device_Interface_ListW(ref Guid guid, string? id, [Out] char[] names, uint length, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)] private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeviceIoControl(SafeFileHandle file, uint code, byte[] input, uint inputSize, [Out] byte[] output, uint outputSize, out uint read, nint overlapped);
    [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint paths, [Out] byte[] pathInfo, ref uint modes, [Out] byte[] modeInfo, nint topology);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo([In, Out] byte[] info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int ChangeDisplaySettingsExW(string device, byte[] settings, nint window, uint flags, nint parameter);
}
