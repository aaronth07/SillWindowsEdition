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

    internal static IReadOnlyList<DesktopDisplay> Build(IReadOnlyList<DesktopDisplay> physical, bool enabled, string? ownedName,
        IReadOnlyList<DesktopDisplay>? knownWhileAttaching = null)
    {
        // GDI sees a new monitor before the driver can confirm ownership. Until
        // then a generic desktop stop must never point at the temporary output.
        var result = physical.Where(display => !VirtualDisplayDriver.SameSource(display.Id, ownedName) &&
            (knownWhileAttaching is null || knownWhileAttaching.Any(previous =>
                previous.Handle == display.Handle && VirtualDisplayDriver.SameSource(display.Id, previous.Id)))).ToList();
        if (enabled)
        {
            var owned = physical.FirstOrDefault(display => VirtualDisplayDriver.SameSource(display.Id, ownedName));
            result.Add(new(Choice, "Virtual Desktop", owned?.Bounds ?? Rectangle.Empty, false, owned?.Handle ?? 0));
        }
        return result;
    }
}
