using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;
using Windows.ApplicationModel.Core;
using Windows.Management.Deployment;

namespace Sill.Windows.Desktop;

public sealed record DesktopApp(string Name, string BundleID);

/// <summary>Only locally discovered Start menu shortcuts and registered app entries can launch.</summary>
public sealed class DesktopApps
{
    private readonly string[] roots;
    private readonly bool includePackages;
    public DesktopApps() : this(new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms }
        .Select(Environment.GetFolderPath)) { includePackages = true; }
    internal DesktopApps(IEnumerable<string> roots) { this.roots = roots.ToArray(); }

    internal sealed record Entry(DesktopApp App, string? Shortcut, string? Executable, AppListEntry? Package);
    internal sealed class Snapshot
    {
        internal readonly Dictionary<string, Entry> Entries = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DesktopApp> binaries = new(StringComparer.OrdinalIgnoreCase);
        internal Snapshot(IEnumerable<Entry> found)
        {
            foreach (var entry in found.OrderBy(e => e.App.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                if (!Entries.TryAdd(entry.App.BundleID, entry)) continue;
                if (entry.Executable is { } path) binaries.TryAdd(path, entry.App);
                if (Entries.Count == 2000) break;
            }
        }

        internal DesktopApp? Match(string? packageId, string? executable)
        {
            if (packageId is not null && Entries.TryGetValue(packageId, out var entry)) return entry.App;
            return executable is null ? null : binaries.GetValueOrDefault(executable);
        }
    }

    private volatile Snapshot current = new([]);
    internal Snapshot Current => current;
    internal static string Id(string prefix, string value) =>
        prefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.ToUpperInvariant())));

    // Several Start menu shortcuts may point to the same executable. Never guess from a
    // window title or take an unrelated foreground window while the application starts.
    internal static DesktopWindow? LaunchedWindow(Entry entry, IReadOnlyList<DesktopWindow> windows,
        HashSet<uint> previous, uint? focused)
    {
        bool Matches(DesktopWindow window) => window.BundleID == entry.App.BundleID ||
            (entry.Executable is not null && string.Equals(window.Executable, entry.Executable, StringComparison.OrdinalIgnoreCase));
        return windows.FirstOrDefault(w => !previous.Contains(w.Id) && Matches(w)) ??
            windows.FirstOrDefault(w => w.Id == focused && Matches(w));
    }

    public IReadOnlyList<DesktopApp> Refresh() => RefreshAsync().GetAwaiter().GetResult();
    internal async Task<IReadOnlyList<DesktopApp>> RefreshAsync()
    {
        var found = new List<Entry>();
        if (DesktopSession.IsAvailable)
        {
            foreach (var root in roots)
            {
                if (!Directory.Exists(root)) continue;
                try
                {
                    foreach (string path in Directory.EnumerateFiles(root, "*.lnk", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System }))
                    {
                        string name = Path.GetFileNameWithoutExtension(path);
                        if (!string.IsNullOrWhiteSpace(name))
                            found.Add(new(new(name, Id("startmenu:", path)), path, ShortcutTarget(path), null));
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (includePackages) await AddPackagesAsync(found).ConfigureAwait(false);
        }
        var snapshot = new Snapshot(found);
        current = snapshot;
        return snapshot.Entries.Values.Select(e => e.App).ToArray();
    }

    private static async Task AddPackagesAsync(List<Entry> found)
    {
        try
        {
            foreach (var package in new PackageManager().FindPackagesForUser(string.Empty))
            {
                try
                {
                    if (package.IsFramework || package.IsResourcePackage) continue;
                    foreach (var entry in await package.GetAppListEntriesAsync().AsTask().ConfigureAwait(false))
                    {
                        var name = entry.DisplayInfo.DisplayName;
                        if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(entry.AppUserModelId))
                            found.Add(new(new(name, Id("package:", entry.AppUserModelId)), null, null, entry));
                    }
                }
                catch (Exception error) when (Unavailable(error)) { }
            }
        }
        catch (Exception error) when (Unavailable(error)) { }
    }

    private static bool Unavailable(Exception error) => error is COMException or InvalidOperationException or
        ArgumentException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or NotSupportedException;

    public bool Launch(string id) => LaunchAsync(id, () => true).GetAwaiter().GetResult();
    internal async Task<bool> LaunchAsync(string id, Func<bool> stillRequested)
    {
        if (!current.Entries.TryGetValue(id, out var entry)) return false;
        try
        {
            if (entry.Shortcut is { } path && !File.Exists(path)) return false;
            if (!stillRequested() || !DesktopSession.IsAvailable) return false;
            if (entry.Package is { } package) return await package.LaunchAsync().AsTask().ConfigureAwait(false);
            // Shell execution can reuse an existing process and return no process handle.
            using var process = Process.Start(new ProcessStartInfo(entry.Shortcut!) { UseShellExecute = true });
            return true;
        }
        catch (Exception error) when (Unavailable(error)) { return false; }
    }

    internal Task<byte[]?> IconAsync(string id)
    {
        if (!current.Entries.TryGetValue(id, out var entry)) return Task.FromResult<byte[]?>(null);
        return entry.Package is { } package ? DesktopImages.PackageIconAsync(package) : DesktopImages.FileIconAsync(entry.Shortcut!);
    }

    // Read the stored path without invoking ShellLink.Resolve or searching for a missing target.
    private static string? ShortcutTarget(string path)
    {
        object? link = null;
        try
        {
            link = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"), true)!);
            ((IPersistFile)link!).Load(path, 0);
            var buffer = new StringBuilder(1024);
            if (((IShellLinkW)link!).GetPath(buffer, buffer.Capacity, 0, 4) != 0) return null;
            string target = Environment.ExpandEnvironmentVariables(buffer.ToString());
            return Path.IsPathFullyQualified(target) && target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? target : null;
        }
        catch (Exception error) when (Unavailable(error) || error is InvalidCastException) { return null; }
        finally { if (link is not null) Marshal.ReleaseComObject(link); }
    }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        [PreserveSig] int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int length, nint findData, uint flags);
    }
}
