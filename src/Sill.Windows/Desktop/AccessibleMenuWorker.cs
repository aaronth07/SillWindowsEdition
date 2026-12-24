using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;

namespace Sill.Windows.Desktop;

public enum DesktopMenuActionResult { Rejected, Invoked, Unknown }

internal sealed record AccessibleMenuRequest(long Handle, int ProcessId, long ProcessStart, string WindowTitle,
    string? ExpectedHash = null, string? Id = null, string? Title = null);
internal sealed record AccessibleMenuResponse(IReadOnlyList<DesktopMenuItem> Items, string Hash, DesktopMenuActionResult Result);

/// <summary>Contains UI Automation provider calls in a process that can be terminated on timeout.</summary>
internal static class AccessibleMenuWorker
{
    internal static string Hash(IReadOnlyList<DesktopMenuItem> items) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(items))));

    internal static AccessibleMenuResponse? Query(AccessibleMenuRequest request, Func<bool>? authorize = null)
    {
        string? executable = Environment.ProcessPath;
        if (executable is null) return null;
        using var worker = new Process { StartInfo = new(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        }};
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            worker.StartInfo.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory,
                System.Reflection.Assembly.GetEntryAssembly()!.GetName().Name + ".dll"));
        worker.StartInfo.ArgumentList.Add("--internal-menu-worker");
        try
        {
            worker.Start();
            var errors = worker.StandardError.ReadToEndAsync();
            var elapsed = Stopwatch.StartNew();
            worker.StandardInput.WriteLine(JsonSerializer.Serialize(request));
            worker.StandardInput.Flush();
            var output = worker.StandardOutput.ReadLineAsync();
            if (!output.Wait(1500)) return null;
            string? line = output.Result;
            if (line == "ready")
            {
                // The provider has revalidated its tree. Recheck host authorization immediately
                // before granting the worker permission to invoke or expand the selected item.
                bool permitted = authorize?.Invoke() ?? true;
                worker.StandardInput.WriteLine(permitted ? "allow" : "deny");
                worker.StandardInput.Flush();
                output = worker.StandardOutput.ReadLineAsync();
                if (!output.Wait(Math.Max(1, 1500 - (int)elapsed.ElapsedMilliseconds))) return null;
                line = output.Result;
            }
            worker.StandardInput.Close();
            if (!worker.WaitForExit(Math.Max(1, 1500 - (int)elapsed.ElapsedMilliseconds))) return null;
            if (worker.ExitCode != 0 || line is null || line.Length > 1_000_000) return null;
            return JsonSerializer.Deserialize<AccessibleMenuResponse>(line);
        }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or InvalidOperationException or JsonException)
        { return null; }
        finally
        {
            try { if (worker.Id != 0 && !worker.HasExited) worker.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }

    // The worker has no retry path. Once invocation begins, any failure is indeterminate.
    internal static int Run() => Task.Run(RunCore).GetAwaiter().GetResult();

    private static int RunCore()
    {
        bool invoking = false;
        try
        {
            string? line = Console.ReadLine();
            if (line is null || line.Length > 32_768) return 2;
            var request = JsonSerializer.Deserialize<AccessibleMenuRequest>(line);
            if (request is null || !ValidWindow(request, requireForeground: request.Id is not null)) return 2;
            var root = AutomationElement.FromHandle((nint)request.Handle);
            if (root.Current.ProcessId != request.ProcessId) return 2;
            int remaining = 500;
            var targets = new Dictionary<string, AutomationElement>(StringComparer.Ordinal);
            var items = Read(root, "/" + Segment(root), request.ProcessId, false, 0, ref remaining, targets);
            string hash = Hash(items);
            var result = DesktopMenuActionResult.Rejected;
            if (request.Id is not null && request.ExpectedHash == hash && ValidWindow(request) &&
                targets.TryGetValue(request.Id, out var target))
            {
                var item = Find(items, request.Id);
                // A second ancestry check prevents a detached or recycled element from being invoked.
                if (item is { Enabled: true, Separator: false } && item.Title == request.Title && target.Current.Name == item.Title && target.Current.IsEnabled && !target.Current.IsOffscreen &&
                    ValidateAncestry(target, root, request.ProcessId, request.Id) && ValidWindow(request))
                {
                    Console.WriteLine("ready");
                    Console.Out.Flush();
                    if (Console.ReadLine() != "allow" || !ValidWindow(request) ||
                        !ValidateAncestry(target, root, request.ProcessId, request.Id) ||
                        target.Current.Name != item.Title || !target.Current.IsEnabled || target.Current.IsOffscreen)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(new AccessibleMenuResponse(items, hash, DesktopMenuActionResult.Rejected)));
                        return 0;
                    }
                    if (target.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var expandObject) &&
                        ((ExpandCollapsePattern)expandObject).Current.ExpandCollapseState == ExpandCollapseState.Collapsed)
                    {
                        invoking = true;
                        ((ExpandCollapsePattern)expandObject).Expand();
                        result = DesktopMenuActionResult.Invoked;
                    }
                    else if (item.Children is null && target.TryGetCurrentPattern(InvokePattern.Pattern, out var invokeObject))
                    {
                        invoking = true;
                        ((InvokePattern)invokeObject).Invoke();
                        result = DesktopMenuActionResult.Invoked;
                    }
                }
            }
            Console.WriteLine(JsonSerializer.Serialize(new AccessibleMenuResponse(items, hash, result)));
            return 0;
        }
        catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
        {
            Console.WriteLine(JsonSerializer.Serialize(new AccessibleMenuResponse([], "",
                invoking ? DesktopMenuActionResult.Unknown : DesktopMenuActionResult.Rejected)));
            return 0;
        }
    }

    private static bool ValidWindow(AccessibleMenuRequest request, bool requireForeground = true)
    {
        nint handle = (nint)request.Handle;
        if (!DesktopSession.IsAvailable || !Native.IsWindow(handle) ||
            (requireForeground && Native.GetAncestor(Native.GetForegroundWindow(), 2) != handle)) return false;
        Native.GetWindowThreadProcessId(handle, out uint pid);
        if (pid != request.ProcessId) return false;
        using var process = Process.GetProcessById(request.ProcessId);
        if (process.StartTime.ToUniversalTime().Ticks != request.ProcessStart) return false;
        var title = new StringBuilder(4096);
        Native.GetWindowText(handle, title, title.Capacity);
        return title.ToString() == request.WindowTitle;
    }

    internal static string ElementId(string path) => "u" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(path)))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Segment(AutomationElement element) => string.Join(",", element.GetRuntimeId().Select(i => i.ToString(CultureInfo.InvariantCulture)));

    private static List<DesktopMenuItem> Read(AutomationElement parent, string path, int pid, bool insideMenu,
        int depth, ref int remaining, Dictionary<string, AutomationElement> targets)
    {
        var result = new List<DesktopMenuItem>();
        if (depth >= 16 || remaining <= 0) return result;
        var walker = TreeWalker.ControlViewWalker;
        for (var child = walker.GetFirstChild(parent); child is not null && remaining > 0; child = walker.GetNextSibling(child))
        {
            remaining--;
            var current = child.Current;
            if (current.ProcessId != pid) continue;
            string id = path + "/" + Segment(child);
            var type = current.ControlType;
            bool menu = insideMenu || type == ControlType.MenuBar || type == ControlType.Menu || type == ControlType.MenuItem;
            var children = Read(child, id, pid, menu, depth + 1, ref remaining, targets);
            if (menu && (type == ControlType.MenuItem || type == ControlType.Separator))
            {
                bool expandable = child.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var expand) &&
                    ((ExpandCollapsePattern)expand).Current.ExpandCollapseState != ExpandCollapseState.LeafNode;
                bool invokable = child.TryGetCurrentPattern(InvokePattern.Pattern, out _);
                bool check = child.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle) &&
                    ((TogglePattern)toggle).Current.ToggleState == ToggleState.On;
                string publicId = ElementId(id);
                if (current.Name.Length > 512 || current.AcceleratorKey.Length > 128) continue;
                targets[publicId] = child;
                result.Add(new(publicId, current.Name, current.IsEnabled && !current.IsOffscreen && (expandable || invokable),
                    type == ControlType.Separator, check, current.AcceleratorKey, children.Count > 0 || expandable ? children : null, 0));
            }
            else result.AddRange(children);
        }
        return result;
    }

    private static DesktopMenuItem? Find(IReadOnlyList<DesktopMenuItem> items, string id)
    {
        foreach (var item in items)
        {
            if (item.Id == id) return item;
            if (item.Children is not null && Find(item.Children, id) is { } child) return child;
        }
        return null;
    }

    private static bool ValidateAncestry(AutomationElement target, AutomationElement root, int pid, string expected)
    {
        var parts = new List<string>();
        var walker = TreeWalker.ControlViewWalker;
        for (var element = target; element is not null && parts.Count < 16; element = walker.GetParent(element))
        {
            if (Automation.Compare(element, root))
            {
                parts.Add(Segment(root));
                return ElementId("/" + string.Join("/", parts.AsEnumerable().Reverse())) == expected;
            }
            if (element.Current.ProcessId != pid) return false;
            parts.Add(Segment(element));
        }
        return false;
    }
}
