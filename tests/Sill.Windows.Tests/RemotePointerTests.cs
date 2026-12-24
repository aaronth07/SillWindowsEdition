using System.Drawing;
using Sill.Windows.Desktop;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class RemotePointerTests
{
    internal static void Run()
    {
        var target = new InputTarget(new(-100, -50, 1001, 1001));
        var motion = new RemotePointerMotion();
        Check(motion.Map(target, "move", .2, .3, false, 10, 0) == (.2, .3), "stock motion is exact");
        foreach (int speed in new[] { 5, 20 })
        {
            motion.Reset();
            Check(motion.Map(target, "move", .2, .3, false, speed, 0) == (.2, .3), "first landing is exact");
            var moved = motion.Map(target, "move", .3, .4, false, speed, 10);
            Check(Math.Abs(moved.X - (.2 + .1 * speed / 10)) < 1e-9, "continuous motion scales");
            Check(motion.Map(target, "leftDown", .3, .4, false, speed, 20) == moved, "click retains adjusted position");
            var dragged = motion.Map(target, "move", .4, .5, true, speed, 30);
            Check(Math.Abs(dragged.X - Math.Clamp(moved.X + .1 * speed / 10, 0, 1)) < 1e-9, "held drag scales");
            Check(motion.Map(target, "leftUp", .4, .5, true, speed, 40) == dragged &&
                motion.Map(target, "scroll", .4, .5, false, speed, 50) == dragged, "release and scroll retain adjusted position");
            Check(motion.Map(target, "move", .41, .51, false, speed, 60) == (.41, .51),
                "an immediate tap after a drag starts at the new absolute point");
            motion.Map(target, "move", .44, .51, false, speed, 61);
            motion.Map(target, "rightDown", .44, .51, false, speed, 62);
            motion.Map(target, "rightUp", .46, .52, true, speed, 63);
            Check(motion.Map(target, "move", .45, .53, false, speed, 64) == (.45, .53),
                "a release with final motion also ends the stroke");
            motion.Reset();
            motion.Map(target, "move", .2, .2, false, speed, 0);
            var tap = motion.Map(target, "move", .8, .8, false, speed, 300);
            Check(tap == (.8, .8) && motion.Map(target, "leftDown", .8, .8, false, speed, 301) == tap, "direct tap lands exactly");
            var directDrag = motion.Map(target, "move", .82, .82, true, speed, 302);
            Check(directDrag == (.82, .82), "a single direct drag preserves absolute coordinates");
            motion.Reset();
            motion.Map(target, "move", .2, .2, false, speed, 0);
            moved = motion.Map(target, "move", .3, .3, false, speed, 10);
            motion.Reported();
            var reanchored = motion.Map(target, "move", moved.X + .02, moved.Y + .02, false, speed, 20);
            Check(Math.Abs(reanchored.X - (moved.X + .02 * speed / 10)) < 1e-9, "host feedback reanchors motion");
        }
        Touch(target);
        Console.WriteLine("PASS pointer motion and synthetic touch using fake sinks.");
    }

    private static void Touch(InputTarget target)
    {
        var api = new FakeApi(); var sink = new Sink();
        using var input = new RemoteInput(() => target, sink, api);
        input.ConfigurePointer(20, true);
        Check(input.Pointer("move", .1, .1) && input.Pointer("leftDown", .1, .1) &&
            input.Pointer("move", .2, .2) && input.Pointer("leftUp", .3, .3), "touch sequence succeeds");
        var frames = api.Packets.Select(p => p.Data.Touch.Pointer).ToArray();
        Check(frames.Length == 4 && api.Packets.All(p => p.Type == PointerNative.Touch) &&
            frames.All(p => p.Type == PointerNative.Touch && p.Id == 1) && sink.Moves.Count == 0,
            "one touch contact is used without cursor warps");
        Check(frames[0].PixelLocation.X == 1000 && frames[0].PixelLocation.Y == 1050 &&
            frames[2].PixelLocation.X == 1200 && frames[3].PixelLocation.X == 1200 &&
            (frames[2].Flags & PenPointerFlags.Update) != 0 && (frames[3].Flags & PenPointerFlags.Up) != 0,
            "virtual-screen offset and final update precede up");
        Check(input.Pointer("leftDown", .4, .4), "new contact");
        input.ReleaseAll();
        Check((api.Packets[^1].Data.Touch.Pointer.Flags & PenPointerFlags.Canceled) != 0 && !input.HasHeldInput,
            "release cancels contact");
        Check(input.Pointer("leftDown", .4, .4), "contact before settings change");
        input.ConfigurePointer(10, false);
        Check((api.Packets[^1].Data.Touch.Pointer.Flags & PenPointerFlags.Canceled) != 0 && !input.HasHeldInput,
            "mode change cancels contact");
        input.ConfigurePointer(10, true);
        api.Fail = true;
        Check(!input.Pointer("leftDown", .4, .4) && input.TouchFailed && !input.HasHeldInput, "failed injection is reported and retires contact");
        api.Fail = false;
        Check(input.Pointer("leftDown", .4, .4), "contact recovers after injection failure");
        sink.Allow = false;
        int before = api.Packets.Count, destroyed = api.Destroyed;
        input.ReleaseAll();
        Check(api.Packets.Count == before && api.Destroyed == destroyed + 1 && !input.HasHeldInput,
            "focus loss retires touch without injecting into an unavailable target");
        sink.Allow = true;
        input.ConfigurePointer(10, false);
        Check(input.Pointer("leftDown", .5, .5) && input.Key(4, true, 0), "mouse button and key are held");
        sink.Allow = false;
        input.ReleaseAll();
        Check(sink.Buttons.Contains(4) && sink.Keys.Contains((0x41, false)) && !input.HasHeldInput,
            "focus loss releases held mouse and key input");
    }

    internal sealed class FakeApi : ISyntheticPointerApi
    {
        internal readonly List<PointerNative.PointerTypeInfo> Packets = [];
        internal bool Fail;
        internal int Destroyed;
        public nint Create(out int error) { error = 0; return 1; }
        public bool TryGetVirtualScreen(out Rectangle bounds) { bounds = new(-1000, -1000, 3000, 3000); return true; }
        public bool Inject(SyntheticPointerHandle device, in PointerNative.PointerTypeInfo sample, out int error)
        { Packets.Add(sample); error = Fail ? 5 : 0; return !Fail; }
        public void Destroy(nint device) => Destroyed++;
    }
    internal sealed class Sink : IInputSink
    {
        internal readonly List<Point> Moves = [];
        internal readonly List<uint> Buttons = [];
        internal readonly List<(ushort, bool)> Keys = [];
        internal bool Allow = true;
        public bool Available(InputTarget target, Point? point) => Allow;
        public bool Move(Point point) { Moves.Add(point); return true; }
        public bool Mouse(uint flags, int data = 0) { Buttons.Add(flags); return true; }
        public bool Key(ushort key, bool down, bool unicode = false) { Keys.Add((key, down)); return true; }
    }
}
