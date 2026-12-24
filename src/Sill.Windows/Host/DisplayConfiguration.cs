using System.Drawing;
using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Sill.Windows.Host;

// A snapshot of Windows' active display configuration. For a detached layout
// keep the complete topology, including virtual modes and dynamic refresh rates.
// All changes are temporary. Do not ask Windows to change unrelated paths.
internal sealed class DisplayConfiguration(byte[] paths, byte[] modes)
{
    internal byte[] Paths { get; } = paths;
    internal byte[] Modes { get; } = modes;
    private const int PathSize = 72, ModeSize = 64;
    private const uint AllPaths = 1, ActivePaths = 2, VirtualModeAware = 0x10, VirtualRefreshAware = 0x40;
    private const uint SuppliedConfig = 0x20, ValidateOnly = 0x40, ApplyChanges = 0x80;
    private const uint SetVirtualModeAware = 0x8000, SetVirtualRefreshAware = 0x20000;
    private const uint PathSupportsVirtualMode = 8;

    internal static DisplayConfiguration? Read(bool includeVirtualModes = true, bool allPaths = false)
    {
        uint flags = allPaths ? AllPaths : ActivePaths;
        if (includeVirtualModes) flags |= VirtualModeAware | VirtualRefreshAware;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            int error = GetDisplayConfigBufferSizes(flags, out uint count, out uint modeCount);
            if (error != 0 || count > 4096 || modeCount > 8192) return null;
            if (count == 0) return new([], []);
            byte[] pathData = new byte[count * PathSize], modeData = new byte[modeCount * ModeSize];
            error = QueryDisplayConfig(flags, ref count, pathData, ref modeCount, modeData, 0);
            if (error == 122) continue; // The topology changed after the size query.
            if (error != 0) return null;
            Array.Resize(ref pathData, (int)count * PathSize);
            Array.Resize(ref modeData, (int)modeCount * ModeSize);
            return new(pathData, modeData);
        }
        return null;
    }

    internal bool Matches(DisplayConfiguration? other) => other is not null &&
        Paths.AsSpan().SequenceEqual(other.Paths) && Modes.AsSpan().SequenceEqual(other.Modes);

    // A missing GDI name may just mean the independent monitor is still
    // starting. Only a disabled output or an actual clone needs extending.
    internal bool NeedsExtension(DisplayConfiguration baseline, (long Adapter, uint Target) target)
    {
        if (!Preserves(baseline, target)) return false;
        for (int i = 0; i < Paths.Length; i += PathSize)
        {
            var path = Paths.AsSpan(i, PathSize);
            if (Target(path) != target) continue;
            for (int j = 0; j < baseline.Paths.Length; j += PathSize)
                if (baseline.Paths.AsSpan(j, 12).SequenceEqual(path[..12])) return true;
            return false;
        }
        return true;
    }

    private static (long Adapter, uint Target) Target(ReadOnlySpan<byte> path) =>
        (ReadInt64LittleEndian(path[20..]), ReadUInt32LittleEndian(path[28..]));

    private ReadOnlySpan<byte> SourceMode(ReadOnlySpan<byte> path)
    {
        uint index = ReadUInt32LittleEndian(path[12..]);
        if ((ReadUInt32LittleEndian(path[68..]) & PathSupportsVirtualMode) != 0) index >>= 16;
        if (index >= Modes.Length / ModeSize) return [];
        var mode = Modes.AsSpan((int)index * ModeSize, ModeSize);
        return ReadUInt32LittleEndian(mode) == 1 && mode.Slice(8, 8).SequenceEqual(path[..8]) &&
            mode.Slice(4, 4).SequenceEqual(path.Slice(8, 4)) ? mode[..36] : [];
    }

    // Mode array order can change as an adapter arrives. Compare the actual
    // source geometry and target identity, never the transient mode indices.
    internal bool Preserves(DisplayConfiguration baseline, (long Adapter, uint Target)? except = null,
        bool ignorePosition = false)
    {
        if (Paths.Length % PathSize != 0 || baseline.Paths.Length % PathSize != 0) return false;
        int count = 0;
        for (int i = 0; i < Paths.Length; i += PathSize)
        {
            var path = Paths.AsSpan(i, PathSize);
            if (Target(path) == except) continue;
            int offset = count++ * PathSize;
            if (offset >= baseline.Paths.Length) return false;
            var old = baseline.Paths.AsSpan(offset, PathSize);
            if (Target(old) != Target(path) || !old[..12].SequenceEqual(path[..12]) ||
                !old.Slice(36, 24).SequenceEqual(path.Slice(36, 24))) return false;
            var a = SourceMode(path);
            var b = baseline.SourceMode(old);
            if (a.IsEmpty || b.IsEmpty || !(ignorePosition ? a[..28].SequenceEqual(b[..28]) : a.SequenceEqual(b))) return false;
        }
        return count == baseline.Paths.Length / PathSize;
    }

    // A driver may be installed with the new target disabled or cloned.
    // Append one source to the confirmed pre-connection layout, avoiding the
    // system-wide Extend command, which can enable other disabled screens.
    internal DisplayConfiguration? Extend(DisplayConfiguration possible, (long Adapter, uint Target) target,
        Point position, VirtualDisplayMode size)
    {
        size.Validate();
        if (Paths.Length % PathSize != 0 || Modes.Length % ModeSize != 0 || possible.Paths.Length % PathSize != 0 ||
            (Paths.Length == 0) != (position == Point.Empty) || position.X < short.MinValue ||
            position.Y < short.MinValue || position.X + (long)size.Width > short.MaxValue ||
            position.Y + (long)size.Height > short.MaxValue) return null;
        for (int i = 0; i < possible.Paths.Length; i += PathSize)
        {
            var candidate = possible.Paths.AsSpan(i, PathSize);
            if (Target(candidate) != target || ReadUInt32LittleEndian(candidate[60..]) == 0 ||
                ReadUInt32LittleEndian(candidate[8..]) == uint.MaxValue) continue;
            bool free = true;
            for (int j = 0; j < Paths.Length; j += PathSize)
            {
                var active = Paths.AsSpan(j, PathSize);
                if (Target(active) == target) return null;
                if (active[..12].SequenceEqual(candidate[..12])) free = false;
                var mode = SourceMode(active);
                if (mode.IsEmpty) return null;
                var rect = new Rectangle(ReadInt32LittleEndian(mode[28..]), ReadInt32LittleEndian(mode[32..]),
                    ReadInt32LittleEndian(mode[16..]), ReadInt32LittleEndian(mode[20..]));
                if (rect.IntersectsWith(new Rectangle(position, new Size(size.Width, size.Height)))) return null;
            }
            if (!free) continue;
            var result = new DisplayConfiguration(new byte[Paths.Length + PathSize], new byte[Modes.Length + ModeSize]);
            Paths.CopyTo(result.Paths, 0);
            Modes.CopyTo(result.Modes, 0);
            var path = result.Paths.AsSpan(Paths.Length, PathSize);
            candidate.CopyTo(path);
            uint features = ReadUInt32LittleEndian(path[68..]) & PathSupportsVirtualMode;
            uint index = (uint)(Modes.Length / ModeSize);
            WriteUInt32LittleEndian(path[12..], features == 0 ? index : (index << 16) | 0xffff);
            WriteUInt32LittleEndian(path[32..], uint.MaxValue); // choose an advertised target signal
            WriteUInt32LittleEndian(path[40..], 1); // identity rotation
            WriteUInt32LittleEndian(path[44..], 128); // preferred scaling
            WriteInt32LittleEndian(path[48..], size.Fps);
            WriteUInt32LittleEndian(path[52..], 1);
            WriteUInt32LittleEndian(path[56..], 0);
            WriteUInt32LittleEndian(path[68..], features | 1);
            var source = result.Modes.AsSpan(Modes.Length);
            WriteUInt32LittleEndian(source, 1); // DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE
            path.Slice(8, 4).CopyTo(source[4..]);
            path[..8].CopyTo(source[8..]);
            WriteInt32LittleEndian(source[16..], size.Width);
            WriteInt32LittleEndian(source[20..], size.Height);
            WriteUInt32LittleEndian(source[24..], 4); // DISPLAYCONFIG_PIXELFORMAT_32BPP
            WriteInt32LittleEndian(source[28..], position.X);
            WriteInt32LittleEndian(source[32..], position.Y);
            return result;
        }
        return null;
    }

    // Only the independently verified Sill path may change. If the driver has
    // already selected the right mode, the only modified bytes are X and Y.
    internal DisplayConfiguration Move((long Adapter, uint Target) target, DisplayBinding source,
        Point position, VirtualDisplayMode? requested)
    {
        if (Modes.Length % ModeSize != 0 ||
            VirtualDisplayDriver.SourceNameRequest(Paths, target.Adapter, target.Target) is null)
            throw new IOException(DisplayBinding.Unavailable);
        requested?.Validate();
        var result = new DisplayConfiguration((byte[])Paths.Clone(), (byte[])Modes.Clone());
        for (int i = 0; i < Paths.Length; i += PathSize)
        {
            var path = result.Paths.AsSpan(i, PathSize);
            if (ReadInt64LittleEndian(path[20..]) != target.Adapter || ReadUInt32LittleEndian(path[28..]) != target.Target)
                continue;
            uint flags = ReadUInt32LittleEndian(path[68..]);
            if ((flags & 1) == 0 || ReadUInt32LittleEndian(path[60..]) == 0 ||
                ReadInt64LittleEndian(path) != source.Adapter || ReadUInt32LittleEndian(path[8..]) != source.Source)
                break;
            uint index = ReadUInt32LittleEndian(path[12..]);
            if ((flags & PathSupportsVirtualMode) != 0) index >>= 16;
            if (index >= Modes.Length / ModeSize) break;
            var mode = result.Modes.AsSpan((int)index * ModeSize, ModeSize);
            // DISPLAYCONFIG_MODE_INFO contains a source mode after its 16-byte header.
            if (ReadUInt32LittleEndian(mode) != 1 || ReadUInt32LittleEndian(mode[4..]) != source.Source ||
                ReadInt64LittleEndian(mode[8..]) != source.Adapter ||
                (ReadInt32LittleEndian(mode[28..]) == 0 && ReadInt32LittleEndian(mode[32..]) == 0))
                break;
            if (requested is { } size)
            {
                WriteInt32LittleEndian(mode[16..], size.Width);
                WriteInt32LittleEndian(mode[20..], size.Height);
                // Let Windows match the new source to an advertised signal mode.
                // In virtual-mode paths this invalidates both target and desktop indices.
                WriteUInt32LittleEndian(path[32..], uint.MaxValue);
                WriteInt32LittleEndian(path[48..], size.Fps);
                WriteUInt32LittleEndian(path[52..], 1);
            }
            long width = ReadUInt32LittleEndian(mode[16..]), height = ReadUInt32LittleEndian(mode[20..]);
            if (width == 0 || height == 0 || position == Point.Empty || position.X < short.MinValue ||
                position.Y < short.MinValue || position.X + width > short.MaxValue || position.Y + height > short.MaxValue)
                break;
            WriteInt32LittleEndian(mode[28..], position.X);
            WriteInt32LittleEndian(mode[32..], position.Y);
            return result;
        }
        throw new IOException(DisplayBinding.Unavailable);
    }

    internal int Validate() => Submit(ValidateOnly);
    internal int Apply() => Submit(ApplyChanges);

    private int Submit(uint action) => SetDisplayConfig((uint)(Paths.Length / PathSize), Paths,
        (uint)(Modes.Length / ModeSize), Modes, SuppliedConfig | SetVirtualModeAware | SetVirtualRefreshAware | action);

    [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint paths, [Out] byte[] pathInfo, ref uint modes, [Out] byte[] modeInfo, nint topology);
    [DllImport("user32.dll")] private static extern int SetDisplayConfig(uint paths, [In] byte[] pathInfo, uint modes, [In] byte[] modeInfo, uint flags);
}
