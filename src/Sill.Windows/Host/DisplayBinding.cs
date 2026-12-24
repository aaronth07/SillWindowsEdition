using System.Buffers.Binary;
using System.Text;

namespace Sill.Windows.Host;

internal sealed class DisplayActivationException() : IOException(DisplayBinding.Unavailable) { }

// GDI names can be reused across hot plugs. Keep the CCD source and monitor
// device path together, scoped to the adapter and target returned by ADD.
internal sealed record DisplayBinding(long Adapter, uint Source, string Name, string Monitor)
{
    internal const string Unavailable = "Windows could not confirm a separate Sill display. Open Settings > System > Display and retry sharing. When the Sill display appears, choose Extend desktop to this display and keep your usual monitor primary.";

    internal string RequireSame(DisplayBinding? current)
    {
        if (current is null) throw new IOException(Unavailable);
        if (Adapter != current.Adapter || Source != current.Source ||
            !VirtualDisplayDriver.SameSource(Name, current.Name) ||
            !string.Equals(Monitor, current.Monitor, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Windows reassigned the virtual display. Restart virtual display sharing.");
        return Name;
    }

    internal static DisplayBinding? Resolve(ReadOnlySpan<byte> paths, long adapter, uint target, Func<byte[], int> query)
    {
        var source = VirtualDisplayDriver.SourceNameRequest(paths, adapter, target);
        if (source is null) return null;
        for (int offset = 0; offset < paths.Length; offset += 72)
        {
            var path = paths.Slice(offset, 72);
            if (!path[..12].SequenceEqual(source.AsSpan(8, 12))) continue;
            // An active path can outlive its monitor during an unplug.
            if ((BinaryPrimitives.ReadUInt32LittleEndian(path[68..]) & 1) == 0 ||
                BinaryPrimitives.ReadUInt32LittleEndian(path[60..]) == 0) return null;

            string device = MonitorName(path, query);
            if (query(source) != 0) return null;
            string name = ReadName(source.AsSpan(20));
            if (string.IsNullOrWhiteSpace(device) || string.IsNullOrWhiteSpace(name)) return null;
            // Separate CCD source identifiers can still refer to a single GDI
            // display. Never issue a GDI mode request for an ambiguous name.
            for (int other = 0; other < paths.Length; other += 72)
            {
                if (other == offset) continue;
                paths.Slice(other, 12).CopyTo(source.AsSpan(8));
                source.AsSpan(20).Clear();
                if (query(source) != 0) return null;
                string otherName = ReadName(source.AsSpan(20));
                if (string.IsNullOrWhiteSpace(otherName) || VirtualDisplayDriver.SameSource(name, otherName)) return null;
            }
            return new(BinaryPrimitives.ReadInt64LittleEndian(path),
                BinaryPrimitives.ReadUInt32LittleEndian(path[8..]), name, device);
        }
        return null;
    }

    internal static string MonitorName(ReadOnlySpan<byte> path, Func<byte[], int> query)
    {
        // DISPLAYCONFIG_TARGET_DEVICE_NAME ends with WCHAR monitorDevicePath[128].
        byte[] monitor = new byte[420];
        BinaryPrimitives.WriteUInt32LittleEndian(monitor, 2);
        BinaryPrimitives.WriteInt32LittleEndian(monitor.AsSpan(4), monitor.Length);
        path.Slice(20, 12).CopyTo(monitor.AsSpan(8));
        return query(monitor) == 0 ? ReadName(monitor.AsSpan(164)) : "";
    }

    private static string ReadName(ReadOnlySpan<byte> bytes)
    {
        string result = Encoding.Unicode.GetString(bytes);
        int end = result.IndexOf('\0');
        return end < 0 ? result : result[..end];
    }
}
