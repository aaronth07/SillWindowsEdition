using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Sill.Windows.Desktop;
using Sill.Windows.Protocol;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class SharedWindowPlacementTests
{
    internal static void Run()
    {
        if (!DesktopSession.IsAvailable)
        {
            Console.WriteLine("SKIP generated window placement because no interactive desktop is available.");
            return;
        }
        nint foreground = GetForegroundWindow();
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(SharedWindowPlacementTests).Assembly.Location);
        start.ArgumentList.Add("--shared-window-placement-window");
        using var child = Process.Start(start) ?? throw new IOException("Generated placement window could not start.");
        try
        {
            string? ready = Read();
            Check(long.TryParse(ready, NumberStyles.Integer, CultureInfo.InvariantCulture, out long raw), "generated placement window reports its handle");
            nint handle = (nint)raw;
            var catalog = new DesktopCatalog();
            DesktopWindow? window = null;
            Wait(() => (window = catalog.RefreshWindows().SingleOrDefault(item => item.Handle == handle && item.ProcessId == child.Id)) is not null);
            var original = window!.Bounds;
            var stage = new Rectangle(original.Left + 100, original.Top + 100, 1200, 800);
            uint dpi = GetDpiForWindow(handle);
            var viewport = new Viewport(800, 600, dpi / 96d, 60);
            var ledger = new SharedWindowSize(catalog);
            try
            {
                ledger.Apply(window.Id, viewport);
                Wait(() => catalog.ResolveWindow(window.Id)?.CaptureBounds.Size == new Size(800, 600));
                Check(!ledger.HasStage, "a physical fitted window remains outside virtual staging");
                Command("delay");
                var normalRestore = Stopwatch.StartNew();
                bool normalRestored = ledger.RestoreAfterSharing();
                Check(!normalRestored && normalRestore.Elapsed < TimeSpan.FromMilliseconds(200),
                    "a busy normal fitted window retains its ledger without blocking the host");
                if (!normalRestored) Wait(ledger.RestoreAfterSharing);
                Wait(() => catalog.ResolveWindow(window.Id)?.Bounds == original);
                ledger.Apply(window.Id, viewport);
                Wait(() => catalog.ResolveWindow(window.Id)?.CaptureBounds.Size == new Size(800, 600));
                Command("minimize");
                Wait(ledger.RestoreAfterSharing);
                Check(Native.IsIconic(handle) && !HasMarker(handle),
                    "a minimized physical fitted window restores its normal placement while remaining minimized");
                Command("normal");
                Wait(() => catalog.ResolveWindow(window.Id)?.Bounds == original);

                Command("minimum");
                ledger.Apply(window.Id, viewport, stage);
                Wait(() => catalog.ResolveWindow(window.Id) is { } current && current.Bounds.Width >= 1000 && current.Bounds.Location != original.Location);
                Check(HasMarker(handle), "native placement attaches a lifetime marker");
                ledger.Apply(window.Id, viewport with { Width = 1100, Height = 750 }, stage);
                Wait(() => catalog.ResolveWindow(window.Id) is { } current && current.CaptureBounds.Size == new Size(1100, 750));
                Command("unconstrained");
                Wait(ledger.Restore);
                Wait(() => catalog.ResolveWindow(window.Id)?.Bounds == original);
                Check(!HasMarker(handle), "native restoration releases its lifetime marker");

                Command("minimum");
                ledger.Apply(window.Id, viewport, stage);
                Wait(() => catalog.ResolveWindow(window.Id)?.Bounds.Width >= 1000);
                Wait(ledger.Restore);
                Wait(() => catalog.ResolveWindow(window.Id) is { } constrained &&
                    constrained.Bounds.Location == original.Location && constrained.Bounds.Size == new Size(1000, 700));
                Check(!HasMarker(handle), "a declared application minimum can acknowledge a constrained restored frame");
                Command("unconstrained");
                SetWindowPos(handle, 0, original.Left, original.Top, original.Width, original.Height, 0x4000 | 0x0010 | 0x0004);
                Wait(() => catalog.ResolveWindow(window.Id)?.Bounds == original);

                Command("delay");
                ledger.Apply(window.Id, viewport, stage);
                ledger.Apply(window.Id, viewport with { Width = 900 }, stage);
                ledger.Apply(window.Id, viewport with { Width = 1000 }, stage);
                Wait(() => catalog.ResolveWindow(window.Id)?.CaptureBounds.Size == new Size(1000, 600));
                Wait(ledger.Restore);
                Wait(() => catalog.ResolveWindow(window.Id)?.Bounds == original);

                foreach (string state in new[] { "minimize", "maximize" })
                {
                    ledger.Apply(window.Id, viewport, stage);
                    Wait(() => ledger.IsWithin(window.Id, stage));
                    Command(state);
                    Check(!ledger.Restore() && ledger.HasStage, "a native " + state + " transition retains its staging ledger");
                    Command("normal");
                    Wait(() => catalog.ResolveWindow(window.Id) is not null);
                    Wait(ledger.Restore);
                    Wait(() => catalog.ResolveWindow(window.Id)?.Bounds == original);
                    Check(!HasMarker(handle), "state transition restoration releases its lifetime marker");
                }

                foreach (string state in new[] { "minimize", "maximize" })
                {
                    ledger.Apply(window.Id, viewport, stage);
                    Wait(() => ledger.IsWithin(window.Id, stage));
                    Command(state);
                    Check(GetForegroundWindow() == foreground, "shutdown fixture enters " + state + " without activating");
                    Wait(ledger.RestoreAfterSharing);
                    Check((state == "minimize" ? Native.IsIconic(handle) : Native.IsZoomed(handle)) && !HasMarker(handle),
                        "final native restoration preserves the " + state + " state and releases its marker");
                    Check(GetForegroundWindow() == foreground, "final " + state + " restoration preserves the foreground window");
                    Command("normal");
                    Wait(() => catalog.ResolveWindow(window.Id)?.Bounds == original);
                }

                ledger.Apply(window.Id, viewport, stage);
                Wait(() => ledger.IsWithin(window.Id, stage));
                Command("minimize");
                Command("delay");
                var shutdown = Stopwatch.StartNew();
                bool restored = ledger.RestoreAfterSharing();
                Check(shutdown.Elapsed < TimeSpan.FromMilliseconds(200),
                    "a busy minimized window accepts final restoration without blocking shutdown");
                if (!restored) Wait(ledger.RestoreAfterSharing);
                Check(Native.IsIconic(handle), "a queued final restoration keeps the busy window minimized");
                Command("normal");
                Wait(() => catalog.ResolveWindow(window.Id)?.Bounds == original);

                ledger.Apply(window.Id, viewport, stage);
                Wait(() => ledger.IsWithin(window.Id, stage));
                Command("move");
                var moved = catalog.ResolveWindow(window.Id)!.Bounds;
                Check(ledger.Restore() && catalog.ResolveWindow(window.Id)?.Bounds == moved, "local native movement remains unchanged during teardown");
                Check(!HasMarker(handle), "local movement teardown releases its lifetime marker");

                foreach (string state in new[] { "minimize", "maximize" })
                {
                    ledger.Apply(window.Id, viewport, stage);
                    Wait(() => ledger.IsWithin(window.Id, stage));
                    Command("move");
                    var local = catalog.ResolveWindow(window.Id)!.Bounds;
                    Command(state);
                    Wait(ledger.RestoreAfterSharing);
                    Check(state == "minimize" ? Native.IsIconic(handle) : Native.IsZoomed(handle),
                        "final restoration preserves the local " + state + " state");
                    Command("normal");
                    Wait(() => catalog.ResolveWindow(window.Id)?.Bounds == local);
                }

                ledger.Apply(window.Id, viewport, stage);
                Wait(() => ledger.IsWithin(window.Id, stage));
                Command("remove-marker");
                var replacement = catalog.ResolveWindow(window.Id)!.Bounds;
                Check(ledger.Restore() && catalog.ResolveWindow(window.Id)?.Bounds == replacement,
                    "a native window without the saved lifetime marker cannot receive restoration");
                Check(GetForegroundWindow() == foreground, "generated placement checks preserve the foreground window");
            }
            finally { _ = ledger.RestoreAfterSharing(); }
            Command("close");
            Check(child.WaitForExit(5000) && child.ExitCode == 0, "generated placement window exits cleanly");
            Console.WriteLine("PASS nonactivating native placement, constraints, queued resizes, state transitions, local movement and lifetime markers.");
        }
        finally
        {
            if (!child.HasExited) { child.Kill(entireProcessTree: true); child.WaitForExit(); }
        }

        string? Read() => child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        void Command(string value)
        {
            child.StandardInput.WriteLine(value); child.StandardInput.Flush();
            Check(Read() == "ok", "generated placement command completes: " + value);
        }
    }

    internal static int RunWindow()
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        using var form = new Fixture
        {
            Text = "Sill placement test fixture", ShowInTaskbar = true,
            StartPosition = FormStartPosition.Manual, Bounds = new Rectangle(40, 40, 640, 480), Opacity = 0
        };
        form.Shown += (_, _) => { Console.WriteLine((long)form.Handle); Console.Out.Flush(); };
        _ = Task.Run(async () =>
        {
            while (await Console.In.ReadLineAsync() is { } command && !form.IsDisposed)
                form.BeginInvoke(() =>
                {
                    switch (command)
                    {
                        case "minimum": form.ConstrainSize = true; break;
                        case "unconstrained": form.ConstrainSize = false; break;
                        case "minimize": ShowWindow(form.Handle, 7); break;
                        case "maximize":
                            SetWindowLongPtr(form.Handle, -16, (nint)(Native.GetWindowLongPtr(form.Handle, -16).ToInt64() | 0x01000000));
                            var area = Screen.FromHandle(form.Handle).WorkingArea;
                            SetWindowPos(form.Handle, 0, area.Left, area.Top, area.Width, area.Height, 0x0010 | 0x0004 | 0x0020);
                            break;
                        case "normal": ShowWindow(form.Handle, 4); break;
                        case "move": form.Location = new(65, 70); break;
                        case "remove-marker":
                            EnumPropsEx(form.Handle, (window, name, _, _) =>
                            {
                                if ((nuint)name > ushort.MaxValue && Marshal.PtrToStringUni(name) is { } property &&
                                    property.StartsWith("Sill.SharedWindowPlacement.", StringComparison.Ordinal)) RemoveProp(window, property);
                                return 1;
                            }, 0);
                            break;
                    }
                    Console.WriteLine("ok"); Console.Out.Flush();
                    if (command == "delay") Thread.Sleep(300);
                    if (command == "close") form.Close();
                });
            if (!form.IsDisposed) form.BeginInvoke(() => form.Close());
        });
        using var timeout = new System.Windows.Forms.Timer { Interval = 60_000 };
        timeout.Tick += (_, _) => form.Close(); timeout.Start();
        Application.Run(form);
        return 0;
    }

    private static void Wait(Func<bool> complete)
    {
        var watch = Stopwatch.StartNew();
        while (!complete())
        {
            Check(watch.Elapsed < TimeSpan.FromSeconds(5), "native placement reaches the expected state");
            Thread.Sleep(10);
        }
    }

    private sealed class Fixture : Form
    {
        internal bool ConstrainSize;
        protected override bool ShowWithoutActivation => true;
        protected override void WndProc(ref Message message)
        {
            base.WndProc(ref message);
            if (message.Msg == 0x0024 && ConstrainSize)
            {
                var limits = Marshal.PtrToStructure<MinMaxInfo>(message.LParam);
                limits.Minimum = new(1000, 700);
                Marshal.StructureToPtr(limits, message.LParam, false);
            }
        }
    }
    [StructLayout(LayoutKind.Sequential)] private struct MinMaxInfo
    {
        internal Point Reserved, Maximum, MaximumPosition, Minimum, MaximumTrack;
    }
    private delegate int PropertyCallback(nint window, nint name, nint value, nint data);
    private static bool HasMarker(nint handle)
    {
        bool found = false;
        EnumPropsEx(handle, (_, name, _, _) =>
        {
            if ((nuint)name > ushort.MaxValue && Marshal.PtrToStringUni(name) is { } property &&
                property.StartsWith("Sill.SharedWindowPlacement.", StringComparison.Ordinal)) found = true;
            return 1;
        }, 0);
        return found;
    }
    [DllImport("user32.dll", EntryPoint = "EnumPropsExW")] private static extern int EnumPropsEx(nint window, PropertyCallback callback, nint data);
    [DllImport("user32.dll", EntryPoint = "RemovePropW", CharSet = CharSet.Unicode)] private static extern nint RemoveProp(nint window, string name);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(nint window, int index, nint value);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ShowWindow(nint window, int command);
}
