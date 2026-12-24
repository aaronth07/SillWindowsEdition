using System.Buffers.Binary;
using System.Drawing;
using System.Text;
using Sill.Windows.Desktop;
using Sill.Windows.Host;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class DisplayBindingTests
{
    internal static void Run()
    {
        byte[] paths = new byte[144];
        // The target LUID need not match the source LUID.
        BinaryPrimitives.WriteInt64LittleEndian(paths, 5);
        paths[8] = 2;
        paths[20] = 4;
        paths[28] = 3;
        paths[60] = paths[68] = 1;
        paths[72] = 6;
        paths[80] = 7;
        paths[92] = 8;
        paths[100] = 9;
        paths[132] = paths[140] = 1;
        string other = "physical";
        int Query(byte[] request)
        {
            if (request[0] == 2)
            {
                Check(request.Length == 420 && request[8] == 4 && request[16] == 3, "monitor query uses the owned target");
                Encoding.Unicode.GetBytes("monitor").CopyTo(request, 164);
            }
            else
            {
                Check(request.Length == 84 && request[0] == 1, "source query uses the GDI name structure");
                Encoding.Unicode.GetBytes(request[8] == 5 ? "owned" : other).CopyTo(request, 20);
            }
            return 0;
        }
        DisplayBinding? Resolve() => DisplayBinding.Resolve(paths, 4, 3, Query);
        DisplayBinding first = Resolve() ?? throw new InvalidOperationException("Missing display binding.");
        Check(first == new DisplayBinding(5, 2, "owned", "monitor"), "source identity and monitor path are bound separately");
        Check(first.RequireSame(first with { Name = "OWNED" }) == "owned", "GDI names are case insensitive");
        foreach (DisplayBinding? changed in new DisplayBinding?[]
        {
            null, first with { Adapter = 7 }, first with { Source = 7 },
            first with { Name = "physical" }, first with { Monitor = "replacement" }
        })
        {
            try { first.RequireSame(changed); }
            catch (IOException) { continue; }
            throw new InvalidOperationException("A missing or reassigned display must stop capture.");
        }
        other = "OWNED";
        Check(Resolve() is null, "separate source IDs cannot alias the owned GDI name");
        other = "physical";
        paths[60] = 0;
        Check(Resolve() is null, "a stale active path after unplug is rejected");
        paths[60] = 1;
        paths[68] = 0;
        Check(Resolve() is null, "inactive target is rejected");
        paths[68] = 1;
        paths.AsSpan(20, 12).CopyTo(paths.AsSpan(92));
        Check(Resolve() is null, "duplicate target identifiers are ambiguous");

        var main = new DesktopDisplay("physical", "Monitor", new(0, 0, 1920, 1080), true, 1);
        var output = new DesktopDisplay("owned", "Sill", new(1920, 0, 1280, 720), false, 2);
        Check(VirtualDisplayDriver.NewOutput([main], [main, output], "owned") &&
            !VirtualDisplayDriver.NewOutput([main], [output], "owned") &&
            !VirtualDisplayDriver.NewOutput([main], [main with { Primary = false }, output], "owned") &&
            !VirtualDisplayDriver.NewOutput([main], [main, output with { Bounds = main.Bounds }], "owned") &&
            !VirtualDisplayDriver.NewOutput([main], [main, output with { Primary = true }], "owned") &&
            !VirtualDisplayDriver.NewOutput([main, output], [main, output], "owned"),
            "activation requires a new independent output and preserves the original layout");
        var mode = VirtualDisplayDriver.ModeRequest(new(1280, 720));
        Check(VirtualDisplayDriver.RequestedPosition(mode) is null, "an unpositioned mode omits DM_POSITION");
        VirtualDisplayDriver.SetPosition(mode, new Point(1920, -120));
        Check(VirtualDisplayDriver.RequestedPosition(mode) == new Point(1920, -120), "tested negative coordinates survive the mode request");
    }
}
