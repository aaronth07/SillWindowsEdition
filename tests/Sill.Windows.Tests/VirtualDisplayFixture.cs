using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Sill.Windows.Desktop;
using Sill.Windows.Host;
using Sill.Windows.Protocol;
using Sill.Windows.Video;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

// Dedicated test machine only. Adding or resizing the owned output changes the Windows
// display topology and can interrupt applications running on other monitors.
internal static class VirtualDisplayFixture
{
    // One attachment for a real session. This fixture is invoked explicitly and
    // refuses to share an adapter or a desktop with another Sill instance.
    internal static async Task RunSessionAsync(bool separate)
    {
        if (!OperatingSystem.IsWindows() || !DesktopSession.IsAvailable || !SingleConsoleSession())
        {
            Console.WriteLine("SKIP display session: an unlocked, single-user console is required.");
            return;
        }
        var otherHosts = Process.GetProcessesByName("Sill.Windows");
        try
        {
            if (otherHosts.Any(process => process.Id != Environment.ProcessId))
            {
                Console.WriteLine("SKIP display session: another Sill instance is running.");
                return;
            }
        }
        finally { foreach (var process in otherHosts) process.Dispose(); }

        bool managed = DisplaySetup.Installed();
        int existingNode = CM_Locate_DevNodeW(out _, @"SWD\SillDisplay\Monitor", 0);
        if (existingNode != 13)
        {
            Console.WriteLine("SKIP display session: an owned display is present or its state is unavailable.");
            return;
        }
        if (!VirtualDisplayDriver.Probe().Available)
        {
            Console.WriteLine("SKIP display session: no ready compatible display backend.");
            return;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        using var driver = VirtualDisplayDriver.OpenForSession(separate);
        var catalog = new DesktopCatalog();
        var baseline = catalog.Displays().ToArray();
        if (baseline.Length == 0 || baseline.Count(display => display.Primary) != 1)
        {
            Console.WriteLine("SKIP display session: the existing desktop cannot be safely verified.");
            return;
        }
        var initialPaths = Paths();
        try
        {
            if (managed && initialPaths.Any(path => path.Available &&
                AdapterPath(path.Adapter).Contains("swd#silldisplay#", StringComparison.OrdinalIgnoreCase)))
            {
                Console.WriteLine("SKIP display session: the managed adapter already has an output.");
                return;
            }
            if (!managed)
            {
                string device = DeviceKey(driver.DevicePath);
                if (initialPaths.Any(path => path.Available && DeviceKey(AdapterPath(path.Adapter)) == device))
                {
                    Console.WriteLine("SKIP display session: the SudoVDA adapter already has an output.");
                    return;
                }
            }
        }
        catch (Exception error) when (error is IOException or Win32Exception)
        {
            Console.WriteLine("SKIP display session: adapter ownership could not be established.");
            return;
        }

        Console.WriteLine($"Display session: {(managed ? "managed" : "SudoVDA")}, separate={separate}.");
        var owner = Guid.NewGuid();
        Process? fixture = null;
        SharedWindowSize? sizing = null;
        DesktopWindow? window = null;
        Rectangle original = default;
        (long Adapter, uint Target)? target = null;
        using var watchdogStop = new CancellationTokenSource();
        Task? watchdog = null;
        var errors = new List<Exception>();
        try
        {
            string name;
            try { name = await driver.AddAsync(owner, new VirtualDisplayMode(1280, 720), default); }
            finally { target = driver.OwnedTarget; }
            watchdog = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
                while (await timer.WaitForNextTickAsync(watchdogStop.Token)) driver.Ping();
            });
            Check(target.HasValue && driver.ActivatedMode.HasValue, "the owned output has a target and active mode");
            var mode = driver.ActivatedMode!.Value;
            var output = catalog.ResolveDisplay(name) ?? throw new IOException("The owned output is unavailable.");

            void VerifySession()
            {
                driver.VerifyOutput(owner);
                var displays = catalog.Displays().ToArray();
                Check(driver.OwnedTarget == target && driver.ActivatedMode == mode,
                    "the owned output identity and mode remain stable");
                Check(displays.Length == baseline.Length + 1 &&
                    displays.Count(display => string.Equals(display.Id, name, StringComparison.OrdinalIgnoreCase)) == 1,
                    "exactly one output is attached");
                VerifyBaseline(catalog, baseline, name);
                Check(!displays.Single(display => string.Equals(display.Id, name, StringComparison.OrdinalIgnoreCase)).Primary,
                    "the owned output does not become primary");
                if (separate) Check(VirtualDisplayDriver.Separated(displays, name), "the owned output has no shared edge or corner");
            }
            VerifySession();
            Console.WriteLine($"PASS {(managed ? "Sill" : "SudoVDA")} display attached at {output.Bounds}, {mode.Fps} Hz, existing layout preserved.");

            fixture = StartWindow(baseline.First(display => display.Primary).Bounds);
            string? ready = await fixture.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(long.TryParse(ready, CultureInfo.InvariantCulture, out long handle), "generated window reports its handle");
            await UntilAsync(() =>
            {
                window = catalog.RefreshWindows().SingleOrDefault(item => item.Handle == (nint)handle && item.ProcessId == fixture.Id);
                return window is not null;
            }, "generated window enters the production catalog");
            original = window!.Bounds;
            sizing = new SharedWindowSize(catalog);
            bool blue = false;
            foreach (var viewport in new[] { new Viewport(800, 600, 1, 60), new Viewport(600, 800, 1, 60), new Viewport(1000, 700, 1, 60) })
            {
                sizing.Apply(window.Id, viewport, output.Bounds);
                await UntilAsync(() => sizing.IsWithin(window.Id, output.Bounds), "the generated window stages on the owned output");
                Check(sizing.HasStage && GetForegroundWindow() != window.Handle, "staging remains nonactivating");
                VerifySession();
                // The sample is visible only on the owned display. Check both
                // capture paths in memory, alternating colors to catch stale frames.
                blue = !blue;
                await SetFixtureAsync(fixture, blue ? "blue" : "green");
                await CheckPictureAsync(new(CaptureTargetKind.Window, window.Handle, (uint)fixture.Id), blue);
                await CheckPictureAsync(new(CaptureTargetKind.Monitor, output.Handle), blue);
                await SetFixtureAsync(fixture, "hide");
                await UntilAsync(() => sizing.Restore() && catalog.ResolveWindow(window.Id)?.Bounds == original,
                    "the generated window returns to its original frame");
                VerifySession();
            }
            Console.WriteLine("PASS viewport staging, live window and monitor pixels, restoration, identity and mode.");
        }
        catch (Exception error) { errors.Add(error); }
        finally
        {
            try
            {
                if (sizing is not null && window is not null)
                    await UntilAsync(() => sizing.RestoreAfterSharing() && catalog.ResolveWindow(window.Id)?.Bounds == original,
                        "the generated window is restored before display removal");
            }
            catch (Exception error) { errors.Add(error); }
            try
            {
                if (fixture is not null)
                {
                    try
                    {
                        if (!fixture.HasExited)
                        {
                            await fixture.StandardInput.WriteLineAsync("close");
                            await fixture.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                        }
                        Check(fixture.ExitCode == 0, "the generated window exits cleanly");
                    }
                    finally
                    {
                        if (!fixture.HasExited) { fixture.Kill(entireProcessTree: true); await fixture.WaitForExitAsync(); }
                        fixture.Dispose();
                    }
                }
            }
            catch (Exception error) { errors.Add(error); }
            try
            {
                await watchdogStop.CancelAsync();
                if (watchdog is not null)
                    try { await watchdog; }
                    catch (OperationCanceledException) when (watchdogStop.IsCancellationRequested) { }
            }
            catch (Exception error) { errors.Add(error); }
            try { await driver.RemoveAsync(owner); }
            catch (Exception error) { errors.Add(error); }
            try
            {
                await UntilAsync(() => SameBaseline(catalog.Displays(), baseline) &&
                    (!target.HasValue || !Paths().Any(path => path.Available && (path.Adapter, path.Target) == target.Value)) &&
                    (!managed || CM_Locate_DevNodeW(out _, @"SWD\SillDisplay\Monitor", 0) == 13),
                    "the owned output is removed and the original layout is restored");
            }
            catch (Exception error) { errors.Add(error); }
        }
        if (errors.Count != 0) throw new AggregateException("Display session fixture failed or cleanup was incomplete.", errors);
        Console.WriteLine("PASS display removed and original layout preserved.");
    }

    private static async Task SetFixtureAsync(Process fixture, string command)
    {
        await fixture.StandardInput.WriteLineAsync(command);
        Check(await fixture.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3)) == command,
            "the test window acknowledged the requested picture");
    }

    private static async Task CheckPictureAsync(CaptureTarget target, bool blue)
    {
        using var capture = new GdiCaptureWorker.GdiCapture(target, new VideoProfile(320, 180, 30, 1_000_000));
        await UntilAsync(() =>
        {
            capture.Capture();
            int matches = 0;
            for (int p = 0; p < capture.Pixels.Length; p += 4)
                if (capture.Pixels[p + (blue ? 0 : 1)] > 200 && capture.Pixels[p + (blue ? 1 : 0)] < 60 &&
                    capture.Pixels[p + 2] < 60 && ++matches > 500) return true;
            return false;
        }, $"the {target.Kind} capture contains the current sample color");
    }

    private static bool SingleConsoleSession()
    {
        uint console = WTSGetActiveConsoleSessionId();
        using var current = Process.GetCurrentProcess();
        if (console == uint.MaxValue || current.SessionId != (long)console ||
            !WTSEnumerateSessionsW(0, 0, 1, out nint sessions, out int count)) return false;
        try
        {
            if (count < 1 || count > 1024) return false;
            int active = 0;
            int size = Marshal.SizeOf<WtsSessionInfo>();
            for (int i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<WtsSessionInfo>(sessions + i * size);
                if (item.State == 0 && ++active > 1) return false;
                if (item.State == 0 && item.SessionId != console) return false;
            }
            return active == 1;
        }
        finally { WTSFreeMemory(sessions); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WtsSessionInfo { internal uint SessionId; internal nint StationName; internal int State; }
    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool WTSEnumerateSessionsW(nint server, int reserved, int version, out nint sessions, out int count);
    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(nint memory);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CM_Locate_DevNodeW(out uint node, string id, uint flags);

    internal static async Task RunAsync()
    {
        if (!OperatingSystem.IsWindows() || !DesktopSession.IsAvailable)
        {
            Console.WriteLine("SKIP virtual display fixture: an unlocked local Windows desktop is required.");
            return;
        }
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        VirtualDisplayDriver driver;
        try { driver = VirtualDisplayDriver.Open(); }
        catch (Exception error) when (error is IOException or Win32Exception or InvalidOperationException)
        {
            Console.WriteLine($"SKIP virtual display fixture: compatible accessible SudoVDA driver unavailable ({error.GetType().Name}).");
            return;
        }
        using (driver)
        {
            var catalog = new DesktopCatalog();
            var baseline = catalog.Displays().ToArray();
            var initialPaths = Paths();
            string device = DeviceKey(driver.DevicePath);
            // SudoVDA's watchdog is shared across its monitors. Avoid participating
            // when another session already owns any connected output on this device.
            if (initialPaths.Any(path => path.Available && DeviceKey(AdapterPath(path.Adapter)) == device))
            {
                Console.WriteLine("SKIP virtual display fixture: the driver already has a connected output; its shared watchdog prevents isolated ownership testing.");
                return;
            }
            if (baseline.Length == 0)
            {
                Console.WriteLine("SKIP virtual display fixture: an existing desktop is required to verify unchanged display placement.");
                return;
            }

            var owner = Guid.NewGuid();
            Guid cleanupOwner = owner;
            var ownedTargets = new HashSet<(long Adapter, uint Target)>();
            Process? fixture = null;
            SharedWindowSize? sizing = null;
            DesktopWindow? window = null;
            bool created = false;
            using var watchdogStop = new CancellationTokenSource();
            Task? watchdog = null;
            try
            {
                string first;
                try { first = await driver.AddAsync(owner, new(1280, 720), default); }
                finally { if (driver.OwnedTarget is { } target) { ownedTargets.Add(target); created = true; } }
                watchdog = Task.Run(async () =>
                {
                    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
                    while (await timer.WaitForNextTickAsync(watchdogStop.Token)) driver.Ping();
                });
                var output = await WaitDisplayAsync(catalog, first, new(1280, 720));
                VerifyBaseline(catalog, baseline, first);
                Check(Paths().Any(path => path.Available && DeviceKey(AdapterPath(path.Adapter)) == device),
                    "the isolation preflight recognizes a connected output on this driver");
                Check(!baseline.Any(display => display.Id == first), "the new driver output belongs only to this fixture");
                Check(!output.Primary, "the fixture output does not become the primary display");
                Console.WriteLine("PASS production virtual display creation and unchanged existing display bounds/primary flags");

                fixture = StartWindow(baseline[0].Bounds);
                string? ready = await fixture.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Check(long.TryParse(ready, CultureInfo.InvariantCulture, out long handle), "generated window reports its handle");
                await UntilAsync(() =>
                {
                    window = catalog.RefreshWindows().SingleOrDefault(item => item.Handle == (nint)handle && item.ProcessId == fixture.Id);
                    return window is not null;
                }, "generated window enters the production catalog");
                Rectangle original = window!.Bounds;
                sizing = new SharedWindowSize(catalog);
                sizing.Apply(window.Id, new Viewport(800, 600, 1, 60));
                await UntilAsync(() => catalog.ResolveWindow(window.Id) is { } current && current.Bounds.Size != original.Size,
                    "production window resizing changes the generated window");
                Check(GetForegroundWindow() != window.Handle, "generated window resize remains nonactivating");
                await UntilAsync(() => sizing.Restore() && catalog.ResolveWindow(window.Id)?.Bounds == original,
                    "production window resize restores the complete original frame");
                Console.WriteLine("PASS production app window resize and restoration using a generated nonactivating window");

                foreach (var mode in new[] { new VirtualDisplayMode(1280, 720), new VirtualDisplayMode(1600, 900) })
                {
                    if (mode.Width != 1280)
                    {
                        await UntilAsync(() => sizing.Restore() && catalog.ResolveWindow(window.Id)?.Bounds == original,
                            "staged fixture restores before owned display resize");
                        if (!await driver.TryChangeModeAsync(owner, mode, default))
                        {
                            await driver.RemoveAsync(owner);
                            await UntilAsync(() => !Paths().Any(path => path.Available &&
                                (ownedTargets.Contains((path.Adapter, path.Target)) || DeviceKey(AdapterPath(path.Adapter)) == device)),
                                "the first owned driver target disconnects before resize");
                            try { first = await driver.AddAsync(owner, mode, default); }
                            finally { if (driver.OwnedTarget is { } target) ownedTargets.Add(target); }
                        }
                        output = await WaitDisplayAsync(catalog, first, new(mode.Width, mode.Height));
                    }
                    VerifyBaseline(catalog, baseline, first);
                    sizing.Apply(window.Id, new Viewport(mode.Width, mode.Height, 1, 60), output.Bounds);
                    await UntilAsync(() => sizing.IsWithin(window.Id, output.Bounds), "generated window stages on the owned monitor");
                    Check(sizing.HasStage && GetForegroundWindow() != window.Handle, "production staging remains nonactivating");
                    await UntilAsync(() => sizing.Restore() && catalog.ResolveWindow(window.Id)?.Bounds == original,
                        "production staging restores the complete original frame");
                }
                Console.WriteLine("PASS production app staging, 1280x720 to 1600x900 display resize, and restoration");

                await driver.RemoveAsync(owner);
                await UntilAsync(() => SameBaseline(catalog.Displays(), baseline), "direct driver lifecycle releases its owned display");
                await watchdogStop.CancelAsync();
                try { await watchdog; }
                catch (OperationCanceledException) when (watchdogStop.IsCancellationRequested) { }
                watchdog = null;

                await using (var desktop = new VirtualDesktop(() => new SessionBackend(driver,
                    value => cleanupOwner = value, target => ownedTargets.Add(target)), sizing.Restore))
                {
                    foreach (var mode in new[] { new VirtualDisplayMode(1280, 720), new VirtualDisplayMode(1600, 900) })
                    {
                        desktop.SetDesired(mode);
                        await UntilAsync(() => desktop.DisplayName is not null || desktop.Error is not null,
                            "the production virtual desktop controller completes creation or resize");
                        Check(desktop.Error is null, "the production virtual desktop controller creates the owned output");
                        output = await WaitDisplayAsync(catalog, desktop.DisplayName!, new(mode.Width, mode.Height));
                        VerifyBaseline(catalog, baseline, output.Id);
                        if (mode.Width != 1280)
                            Check(catalog.ResolveWindow(window.Id)?.Bounds == original,
                                "the production controller restores the staged window before resize");
                        sizing.Apply(window.Id, new Viewport(mode.Width, mode.Height, 1, 60), output.Bounds);
                        await UntilAsync(() => sizing.IsWithin(window.Id, output.Bounds), "controller-owned output hosts only the generated window");
                    }
                }
                Check(!sizing.HasStage && catalog.ResolveWindow(window.Id)?.Bounds == original,
                    "production controller disposal restores the staged fixture before monitor removal");
                Console.WriteLine("PASS production virtual desktop controller resize, restoration callback, and disposal");
            }
            catch (DisplayActivationException) when (created && fixture is null)
            {
                Console.WriteLine("SKIP virtual display resize/staging: Windows could not confirm a separate active output. Display configuration changes require a separate manual test.");
            }
            finally
            {
                try
                {
                    if (sizing is not null) await UntilAsync(sizing.RestoreAfterSharing, "the generated window is restored before final output removal");
                }
                finally
                {
                    var cleanupErrors = new List<Exception>();
                    // Closing only the fixture also makes cleanup safe if its restore fails.
                    try
                    {
                        if (fixture is not null)
                        {
                            try
                            {
                                await fixture.StandardInput.WriteLineAsync("close");
                                await fixture.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                                Check(fixture.ExitCode == 0, "generated child window exits cleanly");
                            }
                            finally
                            {
                                if (!fixture.HasExited) { fixture.Kill(entireProcessTree: true); await fixture.WaitForExitAsync(); }
                                fixture.Dispose();
                            }
                        }
                    }
                    catch (Exception error) { cleanupErrors.Add(error); }
                    try
                    {
                        await watchdogStop.CancelAsync();
                        if (watchdog is not null)
                        {
                            try { await watchdog; }
                            catch (OperationCanceledException) when (watchdogStop.IsCancellationRequested) { }
                        }
                    }
                    catch (Exception error) { cleanupErrors.Add(error); }
                    try
                    {
                        for (int attempt = 0; ; attempt++)
                        {
                            try { await driver.RemoveAsync(cleanupOwner); break; }
                            catch (Exception error) when (attempt < 2 && error is IOException or Win32Exception) { await Task.Delay(100); }
                        }
                    }
                    catch (Exception error) { cleanupErrors.Add(error); }
                    try
                    {
                        await UntilAsync(() => !Paths().Any(path => path.Available && ownedTargets.Contains((path.Adapter, path.Target))),
                            "all fixture-owned driver targets disconnect");
                        await UntilAsync(() => SameBaseline(catalog.Displays(), baseline), "original display topology remains unchanged after cleanup");
                    }
                    catch (Exception error) { cleanupErrors.Add(error); }
                    if (cleanupErrors.Count > 0) throw new AggregateException("Virtual display fixture cleanup failed.", cleanupErrors);
                    Console.WriteLine("PASS owned monitor removal and original display topology after cleanup");
                }
            }
        }
    }

    internal static int RunWindow(string[] args)
    {
        if (args.Length != 2) return 2;
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        using var form = new FixtureWindow
        {
            Text = "Sill virtual display test fixture", StartPosition = FormStartPosition.Manual,
            Bounds = new(int.Parse(args[0], CultureInfo.InvariantCulture), int.Parse(args[1], CultureInfo.InvariantCulture), 640, 480),
            Opacity = 0, FormBorderStyle = FormBorderStyle.Sizable
        };
        form.Shown += (_, _) => { Console.WriteLine((long)form.Handle); Console.Out.Flush(); };
        _ = Task.Run(async () =>
        {
            while (await Console.In.ReadLineAsync() is string command && command is "blue" or "green" or "hide")
            {
                if (form.IsDisposed) return;
                form.Invoke(() =>
                {
                    form.BackColor = command == "blue" ? Color.Blue : Color.Lime;
                    form.Opacity = command == "hide" ? 0 : 1;
                    form.Refresh();
                });
                Console.WriteLine(command);
                Console.Out.Flush();
            }
            if (!form.IsDisposed) form.BeginInvoke(() => form.Close());
        });
        // The child exits on parent-pipe EOF or a bounded lifetime after parent loss.
        using var timeout = new System.Windows.Forms.Timer { Interval = 60_000 };
        timeout.Tick += (_, _) => form.Close();
        timeout.Start();
        Application.Run(form);
        return 0;
    }

    private sealed class FixtureWindow : Form
    {
        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get { var value = base.CreateParams; value.ExStyle |= 0x08000000; return value; }
        }
    }

    // Exercise the real controller while retaining the test's outer driver handle
    // for GUID-specific emergency cleanup if a controller assertion fails.
    private sealed class SessionBackend(VirtualDisplayDriver driver, Action<Guid> ownerCreated,
        Action<(long Adapter, uint Target)> targetCreated) : IVirtualDisplayBackend
    {
        public int WatchdogMilliseconds => driver.WatchdogMilliseconds;
        public async Task<string> AddAsync(Guid owner, VirtualDisplayMode mode, CancellationToken token)
        {
            ownerCreated(owner);
            try { return await driver.AddAsync(owner, mode, token); }
            finally { if (driver.OwnedTarget is { } target) targetCreated(target); }
        }
        public Task<bool> TryChangeModeAsync(Guid owner, VirtualDisplayMode mode, CancellationToken token) =>
            driver.TryChangeModeAsync(owner, mode, token);
        public ValueTask RemoveAsync(Guid owner) => driver.RemoveAsync(owner);
        public void Ping() => driver.Ping();
        public void VerifyOutput(Guid owner) => driver.VerifyOutput(owner);
        public void Dispose() { }
    }

    private static Process StartWindow(Rectangle originalArea)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add("--virtual-display-window");
        start.ArgumentList.Add((originalArea.Left + 24).ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add((originalArea.Top + 24).ToString(CultureInfo.InvariantCulture));
        return Process.Start(start) ?? throw new IOException("The generated window process could not start.");
    }

    private static async Task<DesktopDisplay> WaitDisplayAsync(DesktopCatalog catalog, string name, Size size)
    {
        DesktopDisplay? display = null;
        await UntilAsync(() => (display = catalog.ResolveDisplay(name))?.Bounds.Size == size, "owned output has the requested dimensions");
        return display!;
    }

    private static void VerifyBaseline(DesktopCatalog catalog, DesktopDisplay[] baseline, string owned) =>
        Check(SameBaseline(catalog.Displays().Where(display => display.Id != owned), baseline),
            "all existing display bounds and primary flags remain unchanged");

    private static bool SameBaseline(IEnumerable<DesktopDisplay> actual, DesktopDisplay[] baseline) =>
        actual.Select(item => (item.Id, item.Bounds, item.Primary)).OrderBy(item => item.Id)
            .SequenceEqual(baseline.Select(item => (item.Id, item.Bounds, item.Primary)).OrderBy(item => item.Id));

    private static async Task UntilAsync(Func<bool> test, string assertion)
    {
        var watch = Stopwatch.StartNew();
        while (!test())
        {
            Check(watch.Elapsed < TimeSpan.FromSeconds(10), assertion);
            await Task.Delay(50);
        }
    }

    private readonly record struct DisplayPath(long Adapter, uint Target, bool Available);

    private static DisplayPath[] Paths()
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            int error = GetDisplayConfigBufferSizes(1, out uint paths, out uint modes);
            if (error != 0) throw new Win32Exception(error, "Display topology query failed.");
            Check(paths <= 4096 && modes <= 16384, "display topology buffer sizes are bounded");
            byte[] pathBytes = new byte[paths * 72], modeBytes = new byte[modes * 64];
            error = QueryDisplayConfig(1, ref paths, pathBytes, ref modes, modeBytes, 0);
            if (error == 122) continue;
            if (error != 0) throw new Win32Exception(error, "Display topology query failed.");
            var result = new DisplayPath[paths];
            for (int index = 0; index < result.Length; index++)
            {
                var path = pathBytes.AsSpan(index * 72, 72);
                result[index] = new(BinaryPrimitives.ReadInt64LittleEndian(path[20..]),
                    BinaryPrimitives.ReadUInt32LittleEndian(path[28..]), BinaryPrimitives.ReadUInt32LittleEndian(path[60..]) != 0);
            }
            return result;
        }
        throw new IOException("Display topology changed continuously during the fixture query.");
    }

    private static string AdapterPath(long adapter)
    {
        byte[] request = new byte[276];
        BinaryPrimitives.WriteUInt32LittleEndian(request, 4);
        BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(4), request.Length);
        BinaryPrimitives.WriteInt64LittleEndian(request.AsSpan(8), adapter);
        int error = DisplayConfigGetDeviceInfo(request);
        if (error != 0) throw new Win32Exception(error, "Display adapter identity query failed.");
        return Encoding.Unicode.GetString(request, 20, 256).TrimEnd('\0');
    }

    private static string DeviceKey(string path)
    {
        int guid = path.LastIndexOf("#{", StringComparison.Ordinal);
        if (guid < 0) throw new IOException("The driver device identity could not be matched safely.");
        return path[..guid].TrimStart('\\', '?').ToUpperInvariant();
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint paths, [Out] byte[] pathInfo, ref uint modes, [Out] byte[] modeInfo, nint topology);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo([In, Out] byte[] info);
}
