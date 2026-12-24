using System.Drawing;
using Sill.Windows.Desktop;
using Sill.Windows.Viewer;

namespace Sill.Windows.Tests;

public static class DesktopTests
{
    // Opt-in, aggregate counts only. No screenshots, window titles, paths, or app names.
    internal static void CheckCatalogSummary()
    {
        if (!DesktopSession.IsAvailable)
        {
            Console.WriteLine("SKIP live app enumeration. The active Windows desktop is unavailable.");
            return;
        }
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var apps = new DesktopApps();
        var catalog = Task.Run(apps.RefreshAsync).GetAwaiter().GetResult();
        long elapsed = clock.ElapsedMilliseconds;
        int packages = apps.Current.Entries.Values.Count(entry => entry.Package is not null);
        var windows = new DesktopCatalog();
        clock.Restart();
        var open = windows.RefreshWindows(apps.Current);
        Check(catalog.Select(app => app.BundleID).Distinct().Count() == catalog.Count, "app identifiers are unique");
        Check(catalog.All(app => app.BundleID.Length <= 128), "identifiers fit a launch request");
        Console.WriteLine($"App list: {catalog.Count - packages} shortcuts and {packages} package entries in {elapsed} ms.");
        Console.WriteLine($"Window list: {open.Count} windows including {open.Count(w => w.Minimized)} minimized in {clock.ElapsedMilliseconds} ms.");
    }

    public static void Run()
    {
        CheckTouch();
        RemoteInputModifierTests.Run();
        var manyWindows = Enumerable.Range(1, 300).Select(id =>
            new DesktopWindow((uint)id, "Document", "Editor", "editor", Rectangle.Empty, id, 1)).ToArray();
        var shared = DesktopCatalog.ForSharing(manyWindows, 299, 256);
        Check(shared.Count == 256 && shared.Any(window => window.Id == 299) && shared.Any(window => window.Id == 256),
            "a large desktop catalog retains both its focused and streamed windows");
        Check(shared[0].Id == 299 && shared[1].Id == 1, "focused window precedes the remaining windows in desktop order");
        var minimized = manyWindows[0] with { Minimized = true };
        var mixed = DesktopCatalog.ForSharing([minimized, manyWindows[2], manyWindows[1]], null, null);
        Check(mixed.Select(w => w.Id).SequenceEqual(new uint[] { 3, 2, 1 }), "minimized windows follow open windows");
        Check(DesktopCatalog.IncludeWindow(0x40000, true) && !DesktopCatalog.IncludeWindow(0, true)
            && !DesktopCatalog.IncludeWindow(0x80, false), "owned app windows are eligible while tools and ordinary popups stay private");
        var shortcut = new DesktopApps.Entry(new("Editor", DesktopApps.Id("startmenu:", "Editor.lnk")), "Editor.lnk", "Editor.exe", null);
        var package = new DesktopApps.Entry(new("Reader", DesktopApps.Id("package:", "Reader!App")), null, null, null);
        var catalog = new DesktopApps.Snapshot([shortcut, package, shortcut]);
        Check(catalog.Entries.Count == 2 && catalog.Match(null, "EDITOR.exe") == shortcut.App
            && catalog.Match(package.App.BundleID, "Editor.exe") == package.App,
            "registered package identity takes precedence over executable identity");
        Check(catalog.Match(null, "Other.exe") is null && shortcut.App.BundleID.Length <= 128
            && !shortcut.App.BundleID.Contains("Editor", StringComparison.OrdinalIgnoreCase),
            "app IDs are opaque and fit a launch request");
        var editor = manyWindows[1] with { Executable = "Editor.exe" };
        var reader = manyWindows[2] with { BundleID = package.App.BundleID };
        Check(DesktopApps.LaunchedWindow(shortcut, [reader, editor], [], reader.Id) == editor &&
            DesktopApps.LaunchedWindow(package, [editor, reader], [reader.Id], reader.Id) == reader &&
            DesktopApps.LaunchedWindow(shortcut, [reader, editor], [editor.Id], reader.Id) is null,
            "launch only follows new or focused windows of the requested application");
        var largeCatalog = new DesktopApps.Snapshot(Enumerable.Range(1, 2001)
            .Select(n => new DesktopApps.Entry(new("App", $"app:{n}"), null, null, null)));
        Check(largeCatalog.Entries.Count == 2000 && !largeCatalog.Entries.ContainsKey("app:2001"),
            "launch and icon entries stay within the advertised catalog");
        var sink = new FakeSink();
        var current = new InputTarget(new Rectangle(-100, 40, 201, 101), (nint)42);
        var input = new RemoteInput(() => current, sink);
        Check(input.Pointer("leftDown", 1, 0) && input.Pointer("leftDown", 1, 0), "repeated pointer down");
        Check(sink.LastPoint == new Point(100, 40), "physical coordinate mapping");
        Check(!input.Pointer("move", double.NaN, 0) && !input.Pointer("move", -0.1, 0), "invalid coordinates");
        Check(input.Scroll(.5, .5, .1, .1), "scroll");
        Check(sink.Events.Contains("mouse:4096:-24") && sink.Events.Contains("mouse:2048:12"), "scroll direction");
        Check(input.Key(4, true, 0x100000), "key and modifier");
        Check(sink.Events.Contains("key:17:True:False") && sink.Events.Contains("key:65:True:False"), "HID mapping");
        Check(input.Text("a\r\n\t\b"), "text");
        Check(sink.Events.Count(e => e == "key:13:True:False") == 1, "CRLF once");
        Check(sink.Events.Contains("key:97:True:True"), "Unicode");
        sink.IsAvailable = false;
        Check(!input.Pointer("leftDown", .5, .5) && !input.Key(4, true, 0), "unavailable target");
        input.ReleaseAll();
        Check(sink.Events.Count(e => e == "mouse:4:0") == 1 && sink.Events.Contains("key:65:False:False") && sink.Events.Contains("key:17:False:False"), "release held input once");
        int events = sink.Events.Count; input.ReleaseAll(); Check(sink.Events.Count == events, "release is idempotent");
        Check(RemoteInput.HidToVirtualKey(999) == 0, "unknown HID usage");
        Check(!input.Gesture("swipeUp", 3), "locked target rejects gestures");
        sink.IsAvailable = true;
        sink.Events.Clear();
        Check(!input.Gesture("swipeUp", 2) && !input.Gesture("unknown", 3), "unknown gesture and finger count ignored");
        Check(input.Gesture("swipeLeft", 3) && sink.Events.SequenceEqual(new[] {
            "key:91:True:False", "key:17:True:False", "key:39:True:False",
            "key:39:False:False", "key:17:False:False", "key:91:False:False" }), "desktop gesture releases its chord");
        var work = new Rectangle(-1920, 0, 1920, 1040);
        Check(SharedWindowSize.Fit(new(-400, 800, 320, 200), work, 800, 600, 2, 144) ==
            new Rectangle(-600, 590, 600, 450), "fit at host DPI within a negative-coordinate work area");
        Check(SharedWindowSize.Fit(new(-100, 30, 20, 20), work, 16384, 16384, .25, 192) == work,
            "oversized viewer is contained on its host display");
        Check(DesktopClipboard.IsValidText("test") && !DesktopClipboard.IsValidText("") && !DesktopClipboard.IsValidText("a\0b"), "clipboard text validation");
        Check(DesktopClipboard.IsValidText(new string('a', DesktopClipboard.MaxTextBytes)) && !DesktopClipboard.IsValidText(new string('a', DesktopClipboard.MaxTextBytes + 1)), "clipboard byte limit");
        Check(!new DesktopApps().Launch("unregistered"), "only cataloged apps launch");
        Check(new DesktopCatalog().ResolveWindow(uint.MaxValue) is null, "unknown window rejected");
    }
    private static void CheckTouch()
    {
        var stroke = new TouchStroke();
        foreach (var (dx, dy, scale, expected) in new[] {
            (-60, 0, 1d, "swipeLeft"), (60, 0, 1d, "swipeRight"), (0, -60, 1d, "swipeUp"),
            (0, 60, 1d, "swipeDown"), (0, 0, .5, "pinch"), (0, 0, 1.5, "spread") })
        {
            stroke.Down(1, new(0, 0), 0);
            Check(stroke.Single, "one finger can click");
            stroke.Down(2, new(100, 0), 30);
            Check(stroke.Scrolling, "two fingers scroll");
            stroke.Down(3, new(200, 0), 60);
            stroke.Move(1, new(dx + 100 - 100 * scale, dy));
            stroke.Move(2, new(dx + 100, dy));
            Check(stroke.Up(3, new(dx + 100 + 100 * scale, dy)) == (expected, 3), "touch " + expected);
            Check(!stroke.Scrolling && stroke.Up(2, new()) is null && !stroke.Single && stroke.Up(1, new()) is null,
                "lifting the remaining fingers sends no second action");
        }
        foreach (int count in new[] { 4, 5 })
        {
            for (uint i = 1; i <= count; i++) stroke.Down(i, new(10 * i, 0), i);
            for (uint i = 1; i <= count; i++) stroke.Move(i, new(10 * i, 80));
            var result = stroke.Up(1, new(10, 80));
            Check(count == 4 ? result == ("swipeDown", 4) : result is null, "four fingers swipe and five cancel");
            stroke.Clear();
        }
        stroke.Down(1, new(), 0);
        stroke.Down(2, new(), 10);
        stroke.Down(3, new(), 200);
        stroke.Move(1, new(90, 0));
        stroke.Move(2, new(90, 0));
        Check(stroke.Up(3, new(90, 0)) is null, "a late third contact cannot trigger a desktop gesture");
    }

    private static void Check(bool value, string name) { if (!value) throw new InvalidOperationException("Desktop test failed: " + name); }
    private sealed class FakeSink : IInputSink
    {
        public bool IsAvailable = true;
        public Point LastPoint;
        public List<string> Events = [];
        public bool Available(InputTarget target, Point? point) => IsAvailable;
        public bool Move(Point point) { LastPoint = point; return true; }
        public bool Mouse(uint flags, int data = 0) { Events.Add($"mouse:{flags}:{data}"); return true; }
        public bool Key(ushort key, bool down, bool unicode = false) { Events.Add($"key:{key}:{down}:{unicode}"); return true; }
    }
}



