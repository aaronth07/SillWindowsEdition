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
    private readonly SafeFileHandle? handle;
    private readonly DisplayLease? lease;
    private bool separate;
    private Guid? owned;
    private DisplayBinding? binding;
    private string? softwareInstance;
    private byte[]? verifiedPaths;
    private (DisplayConfiguration Before, DisplayConfiguration Next, Point Location)? pendingMove;
    private Point? isolatedLocation;
    private readonly DesktopCatalog catalog = new();
    internal string DevicePath { get; }
    internal (long Adapter, uint Target)? OwnedTarget { get; private set; }
    public int WatchdogMilliseconds { get; }
    public VirtualDisplayMode? ActivatedMode { get; private set; }

    private VirtualDisplayDriver(DisplayLease lease)
    {
        this.lease = lease;
        DevicePath = Sill.Display.DisplayContract.ServiceName;
        WatchdogMilliseconds = int.MaxValue;
    }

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

    internal const string SetupPrompt = "Add a temporary screen for remote apps or a separate desktop. Sharing your existing screen needs no driver.";

    internal static (bool Available, string Note) Probe()
    {
        if (DisplaySetup.Installed())
            return DisplayLease.ServerProcess() != 0
                ? (true, "The Sill display service is ready. The display connects when a viewer joins.")
                : (false, "The Sill display service is stopped. Start it to share a virtual desktop.");
        try
        {
            using var driver = Open();
            return (true, "SudoVDA is available. The display connects when a viewer joins.");
        }
        catch (Exception error) when (error is IOException or Win32Exception or InvalidOperationException)
        { return (false, SetupPrompt); }
    }

    internal static VirtualDisplayDriver OpenForSession(bool separate)
    {
        var driver = DisplaySetup.Installed() ? new VirtualDisplayDriver(new DisplayLease()) : Open();
        driver.separate = separate;
        return driver;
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
        var baseline = DisplayConfiguration.Read();
        bool extended = false;
        // Set ownership before ADD so partial driver failures can only clean up this identifier.
        owned = owner;
        if (lease is not null)
        {
            softwareInstance = await lease.AttachAsync(token).ConfigureAwait(false);
            mode = StandardMode(mode);
            (OwnedTarget, extended) = await WaitForTargetAsync(softwareInstance, baseline, existing, mode, token)
                .ConfigureAwait(false);
        }
        else
        {
            byte[] output = Call(0x222000, AddRequest(owner, mode), 12);
            OwnedTarget = (BinaryPrimitives.ReadInt64LittleEndian(output), BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(8)));
        }
        var (adapter, target) = OwnedTarget.Value;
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

        bool applied = extended;
        int ApplyMode(string source, byte[] request, uint flags)
        {
            int result = ApplyAtEdge(source, request, flags, mode.Height, ResolveOwned);
            if (flags == 0 && result == 0) applied = true;
            return result;
        }
        // A supplied CCD configuration already requested size and position.
        // Wait for GDI to settle without applying a second mode.
        string name = await ActivateOwnedModeAsync(mode, ResolveOwned,
            extended ? (source, index) => index == -1 ? ReadMode(source, index) : null : ReadMode,
            ApplyMode, Ping, token).ConfigureAwait(false);
        if (ResolveOwned() != name || ReadMode(name, -1) is not { } current || UsableMode(current) is not { } actual)
            throw new IOException("Windows did not confirm the active virtual display.");
        ActivatedMode = actual;
        // Windows often selects the requested mode during plug-in. Avoid a second
        // mode change if the output is already in the desired position.
        if (!applied && DisplayPosition(catalog.Displays(), name, actual.Height, separate) is not null)
        {
            byte[] position = new byte[220];
            BinaryPrimitives.WriteUInt16LittleEndian(position.AsSpan(68), 220);
            if (ApplyAtEdge(name, position, 2, actual.Height, ResolveOwned) != 0 ||
                ApplyAtEdge(name, position, 0, actual.Height, ResolveOwned) != 0)
                throw new IOException(separate ? SeparationFailed : "Windows could not position the virtual display.");
        }
        if (isolatedLocation is not null)
        {
            // SetDisplayConfig can succeed before GDI reports the new position.
            // Only accept a stable, confirmed gap before offering this output.
            for (int poll = 0; poll < 8; poll++)
            {
                Ping();
                await Task.Delay(75, token).ConfigureAwait(false);
                if (catalog.Displays().Any(d => SameSource(d.Id, name) && d.Bounds.Location == isolatedLocation))
                    break;
            }
        }
        VerifyActive(owner);
        if (!NewOutput(existing, catalog.Displays(), name) ||
            baseline is not null && DisplayConfiguration.Read()?.Preserves(baseline, OwnedTarget) != true)
            throw new IOException("The original monitor layout changed while connecting the Sill display. Check Windows Display settings and retry.");
        return name;
    }

    // MttVDD publishes fixed modes. Keep a single landscape work area for phone
    // rotations. The shared app and encoder still follow the viewer's aspect.
    internal static VirtualDisplayMode StandardMode(VirtualDisplayMode requested)
    {
        int longest = Math.Max(requested.Width, requested.Height);
        return longest switch
        {
            <= 1920 => new(1920, 1080, requested.Fps),
            <= 2560 => new(2560, 1440, requested.Fps),
            _ => new(3840, 2160, requested.Fps)
        };
    }

    private async Task<((long Adapter, uint Target) Target, bool Extended)> WaitForTargetAsync(
        string instance, DisplayConfiguration? baseline, IReadOnlyList<DesktopDisplay> existing,
        VirtualDisplayMode mode, CancellationToken token)
    {
        bool Belongs(string path) => SoftwareDisplayIdentity.BelongsTo(path, instance);
        (long Adapter, uint Target)? extended = null;
        for (int count = 0; count < 80; count++)
        {
            token.ThrowIfCancellationRequested();
            if (ActivePaths() is { } paths && SoftwareDisplayIdentity.Resolve(paths, DisplayConfigGetDeviceInfo,
                Belongs) is { } ownedTarget)
            {
                if (extended is not null && ownedTarget != extended) throw new DisplayActivationException();
                verifiedPaths = paths;
                return (ownedTarget, extended.HasValue);
            }
            // Querying every possible source is expensive. Give normal PnP activation
            // time to finish. Never issue a global topology change or retry an apply.
            if (extended is null && baseline is not null && count is 14 or 35 or 60 &&
                DisplayConfiguration.Read(allPaths: true) is { } possible &&
                SoftwareDisplayIdentity.FindTarget(possible.Paths, DisplayConfigGetDeviceInfo, Belongs, false) is { } target &&
                DisplayConfiguration.Read() is { } current && current.NeedsExtension(baseline, target))
            {
                bool isolate = separate && existing.Count > 0;
                var fallback = new VirtualDisplayMode(1920, 1080, 60);
                foreach (var size in new[] { mode, fallback }.Distinct())
                {
                    Point point;
                    try { point = ConnectionPosition(existing, size.Width, size.Height, isolate); }
                    catch (IOException) when (size != fallback) { continue; }
                    var next = baseline.Extend(possible, target, point, size);
                    if (next is null || next.Validate() != 0) continue;
                    token.ThrowIfCancellationRequested();
                    if (DisplayConfiguration.Read(allPaths: true) is not { } fresh ||
                        SoftwareDisplayIdentity.FindTarget(fresh.Paths, DisplayConfigGetDeviceInfo, Belongs, false) != target ||
                        !next.Matches(baseline.Extend(fresh, target, point, size)) ||
                        !current.Matches(DisplayConfiguration.Read()))
                        throw new DisplayActivationException();
                    token.ThrowIfCancellationRequested();
                    if (next.Apply() != 0) throw new IOException(isolate ? SeparationFailed : DisplayBinding.Unavailable);
                    if (isolate) isolatedLocation = point;
                    extended = target;
                    break;
                }
            }
            await Task.Delay(100, token).ConfigureAwait(false);
        }
        throw new DisplayActivationException();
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
        var position = DisplayPosition(layout, source, height, separate, UsableMode(request)?.Width);
        if (flags == 2)
        {
            if (position is { } point) SetPosition(request, point);
            if (BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(72)) == 0) return -2;
        }
        else if (position != RequestedPosition(request))
            throw new IOException("The monitor layout changed during the display test. Retry virtual display sharing.");
        if (!SameSource(source, resolve())) throw new IOException(DisplayBinding.Unavailable);
        if (separate && position is { } gap)
            return ApplyIsolated(gap, request, flags);
        return ChangeMode(source, request, flags);
    }

    private int ApplyIsolated(Point location, byte[] request, uint flags)
    {
        if (OwnedTarget is not { } target || binding is not { } device)
            throw new IOException(DisplayBinding.Unavailable);
        var snapshot = DisplayConfiguration.Read() ?? throw new IOException(DisplayBinding.Unavailable);
        device.RequireSame(DisplayBinding.Resolve(snapshot.Paths, target.Adapter, target.Target, DisplayConfigGetDeviceInfo));
        if (flags == 2)
        {
            pendingMove = null;
            var next = snapshot.Move(target, device, location, UsableMode(request));
            if (next.Validate() != 0) return -2;
            pendingMove = (snapshot, next, location);
            return 0;
        }
        var plan = pendingMove;
        pendingMove = null;
        if (flags != 0 || plan is not { } move || move.Location != location || !move.Before.Matches(snapshot))
            throw new IOException("The display layout changed during setup. Reconnect to try again.");
        if (move.Next.Apply() != 0) throw new IOException(SeparationFailed);
        isolatedLocation = location;
        return 0;
    }

    internal static Point? RequestedPosition(byte[] request) =>
        (BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(72)) & 0x20) == 0 ? null :
            new Point(BinaryPrimitives.ReadInt32LittleEndian(request.AsSpan(76)),
                BinaryPrimitives.ReadInt32LittleEndian(request.AsSpan(80)));

    private const string SeparationFailed = "Windows joined the screens. To share a virtual display, turn off Require a gap between displays in Host settings > Displays.";

    internal static bool Separated(IReadOnlyList<DesktopDisplay> displays, string owned)
    {
        if (!Independent(displays, owned)) return false;
        var area = displays.First(d => SameSource(d.Id, owned)).Bounds;
        // Strict inequalities reject a shared corner as well as a shared edge.
        return displays.All(d => SameSource(d.Id, owned) || d.Bounds.Right < area.Left ||
            d.Bounds.Left > area.Right || d.Bounds.Bottom < area.Top || d.Bounds.Top > area.Bottom);
    }

    internal static Point? DisplayPosition(IReadOnlyList<DesktopDisplay> displays, string owned, int height,
        bool separate, int? newWidth = null)
    {
        var current = displays.FirstOrDefault(d => string.Equals(d.Id, owned, StringComparison.OrdinalIgnoreCase));
        if (current is null || current.Primary || displays.Count < 2) return null;
        int width = newWidth ?? current.Bounds.Width;
        if (separate && Separated(displays, owned))
        {
            var resized = new Rectangle(current.Bounds.Location, new Size(width, height));
            if (resized.Right <= short.MaxValue && resized.Bottom <= short.MaxValue &&
                displays.All(d => d == current || d.Bounds.Right < resized.Left || d.Bounds.Left > resized.Right ||
                    d.Bounds.Bottom < resized.Top || d.Bounds.Top > resized.Bottom)) return null;
        }
        var point = ConnectionPosition(displays.Where(d => d != current).ToArray(), width, height, separate);
        return current.Bounds.Location == point ? null : point;
    }

    internal static Point ConnectionPosition(IReadOnlyList<DesktopDisplay> displays, int width, int height, bool separate)
    {
        if (displays.Count == 0) return Point.Empty;
        // Prefer the lowest right-hand edge. Keep the requested gap large enough
        // to avoid Windows' edge assist, within the signed desktop coordinate range.
        var anchor = displays.OrderByDescending(d => d.Bounds.Right)
            .ThenByDescending(d => d.Bounds.Bottom).First().Bounds;
        int gap = separate ? 1024 : 0;
        int left = anchor.Right + gap;
        if ((long)left + width > short.MaxValue)
        {
            anchor = displays.OrderBy(d => d.Bounds.Left).ThenByDescending(d => d.Bounds.Bottom).First().Bounds;
            left = anchor.Left - gap - width;
            if (left < short.MinValue) throw new IOException(separate ? SeparationFailed : DisplayBinding.Unavailable);
        }
        return new Point(left, Math.Clamp(anchor.Top + (anchor.Height - height) / 2, short.MinValue, short.MaxValue - height));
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
        var layout = catalog.Displays();
        if (!Independent(layout, source))
            throw new IOException(DisplayBinding.Unavailable);
        if (separate && (!Separated(layout, source) || (isolatedLocation is { } location &&
            !layout.Any(d => SameSource(d.Id, source) && d.Bounds.Location == location)))) throw new IOException(SeparationFailed);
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

    public async ValueTask RemoveAsync(Guid owner)
    {
        if (owned != owner) return;
        try
        {
            if (lease is not null) await lease.ReleaseAsync().ConfigureAwait(false);
            else Call(0x222004, owner.ToByteArray(), 0);
        }
        // The driver watchdog can remove this output before session cleanup runs.
        catch (Win32Exception error) when (error.NativeErrorCode == 1168) { }
        owned = null;
        ActivatedMode = null;
        OwnedTarget = null;
        softwareInstance = null;
        verifiedPaths = null;
        pendingMove = null;
        isolatedLocation = null;
        binding = null;
    }

    public void Ping() { if (owned != null && WatchdogMilliseconds != int.MaxValue) Call(0x222220, [], 0); }
    public void Dispose() { lease?.Dispose(); handle?.Dispose(); }

    private byte[] Call(uint code, byte[] input, int outputSize)
    {
        if (handle is null) throw new InvalidOperationException("No SudoVDA device is open.");
        byte[] output = new byte[outputSize];
        if (!DeviceIoControl(handle, code, input, (uint)input.Length, output, (uint)output.Length, out uint read, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "The virtual display driver request failed.");
        if (read != output.Length) throw new IOException("The virtual display driver returned an incompatible response.");
        return output;
    }

    private DisplayBinding? FindBinding(long adapter, uint target)
    {
        if (ActivePaths() is not { } paths) return null;
        if (softwareInstance is { } instance && !paths.AsSpan().SequenceEqual(verifiedPaths))
        {
            if (SoftwareDisplayIdentity.FindTarget(paths, DisplayConfigGetDeviceInfo,
                path => SoftwareDisplayIdentity.BelongsTo(path, instance), true) != (adapter, target))
                throw new DisplayActivationException();
            verifiedPaths = paths;
        }
        return DisplayBinding.Resolve(paths, adapter, target, DisplayConfigGetDeviceInfo);
    }

    internal static byte[]? ActivePaths() => DisplayConfiguration.Read(includeVirtualModes: false)?.Paths;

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
    [DllImport("user32.dll")] internal static extern int DisplayConfigGetDeviceInfo([In, Out] byte[] info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int ChangeDisplaySettingsExW(string device, byte[] settings, nint window, uint flags, nint parameter);
}
