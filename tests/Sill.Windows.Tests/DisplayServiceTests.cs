using System.Buffers.Binary;
using System.Drawing;
using System.Text;
using Sill.Display;
using Sill.Windows.Desktop;
using Sill.Windows.Host;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class DisplayServiceTests
{
    internal static async Task RunAsync()
    {
        using var service = typeof(DisplaySetup).Assembly.GetManifestResourceStream(DisplayContract.FileName);
        Check(service is { Length: > 1024 } && service.ReadByte() == 'M' && service.ReadByte() == 'Z',
            "the optional service is embedded in the viewer");
        var temp = Directory.CreateTempSubdirectory("sill-setup-");
        string file = Path.Combine(temp.FullName, DisplayContract.FileName);
        try
        {
            using var pin = DisplaySetup.PinFile(file, service!);
            Check(pin.Length == service!.Length && File.ReadAllBytes(file).Length == pin.Length,
                "the complete staged helper is readable by setup");
            bool blocked = false;
            try { using var writer = File.OpenWrite(file); }
            catch (IOException) { blocked = true; }
            Check(blocked, "the helper cannot be edited during setup");
        }
        finally { File.Delete(file); temp.Delete(); }
        using var pipe = new Reply(@"SWD\SillDisplay\Monitor");
        Check(await DisplayLease.RequestAsync(pipe, default) == @"SWD\SillDisplay\Monitor" && pipe.GetBuffer()[0] == 1,
            "the display request sends a single opcode and accepts a named device");
        foreach (var code in new byte[] { 7, 8 })
        {
            using var failure = new Reply(new byte[] { 0, code, 0x57, 0, 7, 0x80 });
            bool explained = false;
            try { await DisplayLease.RequestAsync(failure, default); }
            catch (IOException e) { explained = e.Message.Contains("0x80070057") &&
                e.Message.Contains(code == 7 ? "create" : "connect"); }
            Check(explained, "display startup and enumeration failures preserve their Windows status");
        }
        foreach (var invalid in new byte[][] { [0, 2], [0, 3], [0, 4], [0, 5], [0, 6], [0, 7, 1], [0, 8], [0, 9], [0, 10], [0], [201], [3, 1], [1, 0], [3, 65, 66, 67] })
        {
            using var reply = new Reply(invalid);
            bool rejected = false;
            try { await DisplayLease.RequestAsync(reply, default); }
            catch (IOException) { rejected = true; }
            Check(rejected, "invalid and truncated replies cannot select an output");
        }
        await CheckRemovalPollingAsync();
        CheckIdentity();
        CheckIsolatedConfiguration();
        CheckExtensionConfiguration();
        Check(!HostPreferences.Default.SeparateDisplays, "the default layout works when Windows requires a shared edge");
        Console.WriteLine("PASS display setup resource, lease framing, identity and configuration using simulated paths.");
    }

    private sealed class PollClock : TimeProvider
    {
        internal long Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
        internal ValueTask Delay(TimeSpan interval) { Ticks += interval.Ticks; return ValueTask.CompletedTask; }
    }

    private static async Task CheckRemovalPollingAsync()
    {
        var clock = new PollClock();
        Check(await DisplayLease.ConfirmRemovalAsync(() => clock.Ticks >= TimeSpan.FromMilliseconds(1500).Ticks,
            true, clock, clock.Delay) && clock.Ticks == TimeSpan.FromMilliseconds(1500).Ticks,
            "an acknowledged device may take more than one second to disappear");
        clock.Ticks = 0;
        Check(!await DisplayLease.ConfirmRemovalAsync(() => false, true, clock, clock.Delay) &&
            clock.Ticks == TimeSpan.FromSeconds(5).Ticks,
            "removal confirmation times out after five seconds without declaring success");
        Check(!await DisplayLease.ConfirmRemovalAsync(() => false, false, clock, clock.Delay) &&
            clock.Ticks == TimeSpan.FromSeconds(5).Ticks &&
            await DisplayLease.ConfirmRemovalAsync(() => true, false, clock, clock.Delay),
            "a retry checks immediately and recognizes a device that has disappeared");
    }

    private static void CheckExtensionConfiguration()
    {
        const int pathSize = 72, modeSize = 64;
        var target = (Adapter: 9L, Target: 6u);
        var size = new VirtualDisplayMode(1920, 1080, 60);
        foreach (bool virtualMode in new[] { false, true })
        {
            // Each path has a corresponding source mode, including duplicate
            // sources in the all-paths fixture. No Windows APIs are invoked.
            DisplayConfiguration Snapshot(params (uint Source, uint Target, int X, int Y, bool Active, bool Available)[] entries)
            {
                byte[] paths = new byte[entries.Length * pathSize], modes = new byte[entries.Length * modeSize];
                for (int i = 0; i < entries.Length; i++)
                {
                    var (source, output, x, y, active, available) = entries[i];
                    var path = paths.AsSpan(i * pathSize, pathSize);
                    var mode = modes.AsSpan(i * modeSize, modeSize);
                    BinaryPrimitives.WriteInt64LittleEndian(path, 7);
                    BinaryPrimitives.WriteUInt32LittleEndian(path[8..], source);
                    BinaryPrimitives.WriteUInt32LittleEndian(path[12..], virtualMode ? ((uint)i << 16) | 0xffffu : (uint)i);
                    BinaryPrimitives.WriteInt64LittleEndian(path[20..], 9);
                    BinaryPrimitives.WriteUInt32LittleEndian(path[28..], output);
                    BinaryPrimitives.WriteUInt32LittleEndian(path[60..], available ? 1u : 0u);
                    BinaryPrimitives.WriteUInt32LittleEndian(path[68..], (virtualMode ? 8u : 0u) | (active ? 1u : 0u));
                    BinaryPrimitives.WriteUInt32LittleEndian(mode, 1);
                    BinaryPrimitives.WriteUInt32LittleEndian(mode[4..], source);
                    BinaryPrimitives.WriteInt64LittleEndian(mode[8..], 7);
                    BinaryPrimitives.WriteInt32LittleEndian(mode[16..], 1920);
                    BinaryPrimitives.WriteInt32LittleEndian(mode[20..], 1080);
                    BinaryPrimitives.WriteUInt32LittleEndian(mode[24..], 4);
                    BinaryPrimitives.WriteInt32LittleEndian(mode[28..], x);
                    BinaryPrimitives.WriteInt32LittleEndian(mode[32..], y);
                }
                return new(paths, modes);
            }

            var primary = (0u, 4u, 0, 0, true, true);
            var second = (1u, 5u, 1920, 0, true, true);
            var cloned = (0u, 6u, 0, 0, true, true);
            var independent = (2u, 6u, 4864, 0, true, true);
            var baseline = Snapshot(primary, second);
            var clone = Snapshot(primary, second, cloned);
            var activated = Snapshot(primary, second, independent);
            var all = Snapshot((0u, 6u, 0, 0, false, true), (2u, 6u, 0, 0, false, true),
                (3u, 7u, 0, 0, false, true));
            Check(baseline.NeedsExtension(baseline, target) && clone.NeedsExtension(baseline, target) &&
                !activated.NeedsExtension(baseline, target), "only a disabled or cloned owned target needs extension");
            Check(activated.Preserves(baseline, target) && !activated.Preserves(baseline),
                "the new owned target is the only permitted addition");
            var hotplug = Snapshot(primary, second, independent, (3u, 7u, 6784, 0, true, true));
            Check(!hotplug.Preserves(baseline, target) && !hotplug.NeedsExtension(baseline, target),
                "an unrelated hotplug prevents extension");
            var moved = Snapshot(primary, (1u, 5u, 2000, 0, true, true), cloned);
            Check(!moved.Preserves(baseline, target) && moved.Preserves(baseline, target, ignorePosition: true) &&
                !moved.NeedsExtension(baseline, target), "changed physical positions are detected");
            var changed = Snapshot(primary, (1u, 8u, 1920, 0, true, true), cloned);
            Check(!changed.Preserves(baseline, target) && !changed.NeedsExtension(baseline, target),
                "a changed physical target prevents extension");
            var resized = Snapshot(primary, second, cloned);
            BinaryPrimitives.WriteInt32LittleEndian(resized.Modes.AsSpan(modeSize + 16), 1280);
            Check(!resized.Preserves(baseline, target, ignorePosition: true),
                "ignoring position does not ignore a changed physical mode");

            var reordered = Snapshot(primary, second, independent);
            byte[] saved = reordered.Modes.AsSpan(0, modeSize).ToArray();
            reordered.Modes.AsSpan(modeSize, modeSize).CopyTo(reordered.Modes.AsSpan(0, modeSize));
            saved.CopyTo(reordered.Modes, modeSize);
            BinaryPrimitives.WriteUInt32LittleEndian(reordered.Paths.AsSpan(12), virtualMode ? 0x1ffffu : 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(reordered.Paths.AsSpan(pathSize + 12), virtualMode ? 0xffffu : 0u);
            Check(reordered.Preserves(baseline, target), "source mode array reordering does not imply physical movement");

            var point = new Point(4864, 0);
            var result = baseline.Extend(all, target, point, size);
            Check(result is not null && result.Preserves(baseline, target) &&
                result.Paths.AsSpan(0, baseline.Paths.Length).SequenceEqual(baseline.Paths) &&
                result.Modes.AsSpan(0, baseline.Modes.Length).SequenceEqual(baseline.Modes) &&
                BinaryPrimitives.ReadUInt32LittleEndian(result.Paths.AsSpan(2 * pathSize + 8)) == 2 &&
                BinaryPrimitives.ReadUInt32LittleEndian(result.Paths.AsSpan(2 * pathSize + 12)) == (virtualMode ? 0x2ffffu : 2u) &&
                BinaryPrimitives.ReadUInt32LittleEndian(result.Paths.AsSpan(2 * pathSize + 32)) == uint.MaxValue &&
                BinaryPrimitives.ReadInt32LittleEndian(result.Paths.AsSpan(2 * pathSize + 48)) == size.Fps &&
                BinaryPrimitives.ReadInt32LittleEndian(result.Modes.AsSpan(2 * modeSize + 16)) == size.Width &&
                BinaryPrimitives.ReadInt32LittleEndian(result.Modes.AsSpan(2 * modeSize + 20)) == size.Height &&
                BinaryPrimitives.ReadInt32LittleEndian(result.Modes.AsSpan(2 * modeSize + 28)) == point.X &&
                BinaryPrimitives.ReadUInt32LittleEndian(result.Paths.AsSpan(2 * pathSize + 68)) == (virtualMode ? 9u : 1u),
                "extension uses the free source and preserves the complete physical configuration");
            Check(baseline.Extend(Snapshot(cloned), target, point, size) is null &&
                baseline.Extend(Snapshot((2u, 6u, 0, 0, false, false)), target, point, size) is null &&
                baseline.Extend(Snapshot((uint.MaxValue, 6u, 0, 0, false, true)), target, point, size) is null &&
                activated.Extend(all, target, point, size) is null, "busy, unavailable and already active targets are rejected");
            Check(baseline.Extend(all, target, Point.Empty, size) is null &&
                baseline.Extend(all, target, new Point(1800, 0), size) is null &&
                baseline.Extend(all, target, new Point(32000, 0), size) is null,
                "primary, overlapping and out-of-range positions are rejected");
            Check(baseline.Extend(all, target, new Point(30000, 0), new(3840, 2160, 60)) is null &&
                baseline.Extend(all, target, new Point(30000, 0), size) is not null,
                "a smaller fallback mode can fit when the requested mode does not");
            var empty = Snapshot();
            Check(empty.Extend(all, target, Point.Empty, size) is { } headless && headless.Preserves(empty, target) &&
                empty.Extend(all, target, new Point(1, 0), size) is null, "headless activation uses the primary origin");
        }

        DesktopDisplay[] displays = [new("physical", "Monitor", new(0, 0, 1920, 1080), true, 1)];
        Check(VirtualDisplayDriver.ConnectionPosition([], 1920, 1080, true) == Point.Empty &&
            VirtualDisplayDriver.ConnectionPosition(displays, 1920, 1080, false) == new Point(1920, 0) &&
            VirtualDisplayDriver.ConnectionPosition(displays, 1920, 1080, true) == new Point(2944, 0),
            "connection positions support headless, adjacent and isolated layouts");
        DesktopDisplay[] nearRight = [new("edge", "Monitor", new(29000, 0, 1920, 1080), true, 1)];
        Check(VirtualDisplayDriver.ConnectionPosition(nearRight, 1920, 1080, true) == new Point(26056, 0) &&
            VirtualDisplayDriver.ConnectionPosition(nearRight, 1920, 1080, false) == new Point(27080, 0),
            "both layouts can fall back to the left within desktop coordinate limits");
        DesktopDisplay[] full = [new("left", "Left", new(-32000, 0, 1920, 1080), true, 1),
            new("right", "Right", new(30000, 0, 1920, 1080), false, 2)];
        bool rejected = false;
        try { VirtualDisplayDriver.ConnectionPosition(full, 1920, 1080, true); }
        catch (IOException) { rejected = true; }
        Check(rejected, "isolation fails when neither side has enough bounded space");
    }

    // Query only. Never record PnP paths, write a layout or open a driver.
    internal static void CheckReadback()
    {
        var active = DisplayConfiguration.Read() ?? throw new InvalidOperationException("No active Windows display paths are available.");
        var paths = active.Paths;
        Check(active.Matches(DisplayConfiguration.Read()), "stable virtual-mode-aware configuration readback");
        int resolved = 0;
        SoftwareDisplayIdentity.Resolve(paths, VirtualDisplayDriver.DisplayConfigGetDeviceInfo, path =>
        {
            var instance = SoftwareDisplayIdentity.InstanceIds(path).FirstOrDefault();
            if (instance is not null)
            {
                Check(SoftwareDisplayIdentity.BelongsTo(path, instance), "repeatable PnP device interface lookup");
                resolved++;
            }
            return false;
        });
        Check(resolved > 0, "Windows can resolve an independent display path to an active adapter or monitor");
        Console.WriteLine("PASS Windows display and Plug and Play identity readback. No configuration changes.");
    }

    private static void CheckIsolatedConfiguration()
    {
        foreach (bool virtualMode in new[] { false, true })
        {
            byte[] paths = new byte[144], modes = new byte[256];
            for (int i = 0; i < 2; i++)
            {
                var path = paths.AsSpan(i * 72, 72);
                path[0] = 7;
                path[8] = (byte)i;
                path[20] = 9;
                path[28] = (byte)(i + 4);
                path[60] = 1;
                path[68] = virtualMode ? (byte)9 : (byte)1;
                BinaryPrimitives.WriteInt32LittleEndian(path[12..], virtualMode ? (i * 2 << 16) | 65535 : i * 2);
                var mode = modes.AsSpan(i * 128, 64);
                mode[0] = 1;
                mode[4] = (byte)i;
                mode[8] = 7;
                BinaryPrimitives.WriteInt32LittleEndian(mode[16..], 1920);
                BinaryPrimitives.WriteInt32LittleEndian(mode[20..], 1080);
                BinaryPrimitives.WriteInt32LittleEndian(mode[28..], 1920 * i);
            }
            var original = new DisplayConfiguration(paths, modes);
            var owner = new DisplayBinding(7, 1, "virtual", "monitor");
            var move = original.Move((9, 5), owner, new(2944, -120), null);
            var expected = (byte[])modes.Clone();
            BinaryPrimitives.WriteInt32LittleEndian(expected.AsSpan(156), 2944);
            BinaryPrimitives.WriteInt32LittleEndian(expected.AsSpan(160), -120);
            Check(move.Paths.SequenceEqual(paths) && move.Modes.SequenceEqual(expected) && !move.Matches(original),
                "moving an isolated output modifies only its source position");
            var resize = original.Move((9, 5), owner, new(2944, 0), new(1280, 720, 60));
            Check(resize.Paths.Take(72).SequenceEqual(paths.Take(72)) && resize.Modes.Take(128).SequenceEqual(modes.Take(128))
                && BinaryPrimitives.ReadInt32LittleEndian(resize.Modes.AsSpan(144)) == 1280 &&
                BinaryPrimitives.ReadInt32LittleEndian(resize.Paths.AsSpan(104)) == -1 &&
                BinaryPrimitives.ReadInt32LittleEndian(resize.Paths.AsSpan(120)) == 60, "one initial size and position change preserves physical modes");
            void Reject(uint target, DisplayBinding binding, int x = 2944)
            {
                try { original.Move((9, target), binding, new(x, 0), null); }
                catch (IOException) { return; }
                throw new InvalidOperationException("Unsafe display position or stale binding accepted.");
            }
            Reject(4, owner with { Source = 0 });
            Reject(5, owner with { Source = 0 });
            Reject(5, owner, 64000);
            modes[132] = 0;
            Reject(5, owner);
            modes[132] = 1;
            paths[80] = 0;
            Reject(5, owner);
        }
    }

    private static void CheckIdentity()
    {
        byte[] paths = new byte[144];
        for (int i = 0; i < 2; i++)
        {
            var path = paths.AsSpan(i * 72, 72);
            path[0] = (byte)(10 + i);
            path[8] = (byte)(2 + i);
            path[20] = (byte)(4 + i);
            path[28] = (byte)(7 + i);
            path[60] = path[68] = 1;
        }
        int Query(byte[] info)
        {
            int type = BinaryPrimitives.ReadInt32LittleEndian(info);
            int index = type == 1 ? info[8] - 10 : info[8] - 4;
            string name = type switch { 4 => "adapter", 1 => "source", 2 => "monitor", _ => throw new InvalidOperationException() };
            Encoding.Unicode.GetBytes(name + index).CopyTo(info, type == 2 ? 164 : 20);
            return 0;
        }
        Check(SoftwareDisplayIdentity.Resolve(paths, Query, path => path == "adapter1") == (5L, 8u) &&
            SoftwareDisplayIdentity.Resolve(paths, Query, path => path == "monitor1") == (5L, 8u),
            "lease ownership can be verified by adapter or by the monitor's parent");
        Check(SoftwareDisplayIdentity.Resolve(paths, Query, _ => false) == null, "an unrelated physical hot plug cannot be selected");
        bool rejected = false;
        try { SoftwareDisplayIdentity.Resolve(paths, Query, _ => true); }
        catch (IOException) { rejected = true; }
        Check(rejected, "reject a global driver configuration offering multiple monitors");
        paths.AsSpan(0, 12).CopyTo(paths.AsSpan(72));
        Check(SoftwareDisplayIdentity.Resolve(paths, Query, name => name == "adapter1") is null,
            "a cloned desktop is never a valid staging surface");
        rejected = false;
        try { SoftwareDisplayIdentity.Resolve(paths, Query, _ => true); }
        catch (IOException) { rejected = true; }
        Check(rejected, "a second cloned target cannot bypass the single monitor limit");
        paths[140] = 0;
        Check(SoftwareDisplayIdentity.FindTarget(paths, Query, name => name == "adapter1", activeOnly: false) == (5L, 8u) &&
            SoftwareDisplayIdentity.FindTarget(paths, Query, name => name == "adapter1", activeOnly: true) is null,
            "an available disabled target can be found but must not become a source until activated");
    }

    // Deliberately limited to file validation. This test never runs a setup tool.
    internal static void VerifyPackage(string package)
    {
        byte[] download = File.ReadAllBytes(package);
        var scratch = Directory.CreateTempSubdirectory("sill-display-validation-");
        try
        {
            DisplaySetup.Unpack(download, scratch.FullName);
            Check(scratch.GetFiles().Length == 3 && DisplayContract.DriverFiles.All(entry =>
                DisplayContract.Matches(File.ReadAllBytes(Path.Combine(scratch.FullName, entry.Name)), entry.Hash)),
                "verified package extracts just the signed driver files");
            download[^1] ^= 1;
            bool failed = false;
            try { DisplaySetup.Unpack(download, scratch.FullName); }
            catch (InvalidDataException) { failed = true; }
            Check(failed, "tamper detection runs before file writes");
            Console.WriteLine("PASS pinned display package, expected payloads and corruption rejection. Nothing installed.");
        }
        finally
        {
            foreach (var entry in DisplayContract.DriverFiles) File.Delete(Path.Combine(scratch.FullName, entry.Name));
            scratch.Delete();
        }
    }

    private sealed class Reply : MemoryStream
    {
        internal Reply(string id) : this([(byte)id.Length, .. Encoding.ASCII.GetBytes(id)]) { }
        internal Reply(byte[] data) { WriteByte(0); Write(data); Position = 0; }
    }
}
