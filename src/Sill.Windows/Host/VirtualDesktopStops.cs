using System.Drawing;
using Sill.Windows.Desktop;

namespace Sill.Windows.Host;

internal static class VirtualDesktopStops
{
    internal const string Choice = "sill-virtual-desktop";

    // Windows may reuse a device name after unplugging a monitor. Only the
    // virtual stop can change handles as its pending output becomes ready.
    internal static DesktopDisplay? Resolve(IReadOnlyList<DesktopDisplay> available, DesktopDisplay? selected) =>
        selected is null ? null : available.FirstOrDefault(display => display.Id == selected.Id &&
            (display.Id == Choice || display.Handle == selected.Handle));

    internal static IReadOnlyList<DesktopDisplay> Build(IReadOnlyList<DesktopDisplay> physical, bool enabled, string? ownedName)
    {
        var result = physical.Where(display => display.Id != ownedName).ToList();
        if (enabled)
        {
            var owned = physical.FirstOrDefault(display => display.Id == ownedName);
            result.Add(new(Choice, "Virtual Desktop", owned?.Bounds ?? Rectangle.Empty, false, owned?.Handle ?? 0));
        }
        return result;
    }
}
