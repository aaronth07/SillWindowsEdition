using System.Drawing;
using Sill.Windows.Desktop;

namespace Sill.Windows.Tests;

internal static class RemoteInputModifierTests
{
    internal static void Run()
    {
        foreach (var (left, right, flags, vk) in new (ushort, ushort, ulong, ushort)[]
        {
            (224, 228, 0x40000, 0x11), (227, 231, 0x100000, 0x11),
            (225, 229, 0x20000, 0x10), (226, 230, 0x80000, 0x12)
        })
        foreach (bool reverse in new[] { false, true })
        {
            var sink = new Sink();
            using var input = new RemoteInput(() => new InputTarget(new Rectangle(0, 0, 100, 100)), sink);
            ushort first = reverse ? right : left, second = reverse ? left : right;
            Check(input.Key(first, true, flags) && input.Key(second, true, flags) &&
                input.Key(first, false, flags), "two modifiers can overlap");
            Check(sink.Events.SequenceEqual(new[] { (vk, true) }), "releasing one keeps the shared Windows modifier down");
            Check(input.Key(42, true, flags) && input.Key(42, false, flags) && input.Key(second, false, 0), "chord completes");
            Check(sink.Events.SequenceEqual(new[] { (vk, true), ((ushort)8, true), ((ushort)8, false), (vk, false) }),
                "the last modifier release sends one key-up");
            input.ReleaseAll();
            Check(sink.Events.Count == 4, "release is idempotent");

            Check(input.Key(first, true, flags) && input.Key(second, true, flags), "modifiers can be pressed again");
            input.ReleaseAll();
            Check(sink.Events[^2] == (vk, true) && sink.Events[^1] == (vk, false), "cancellation releases a shared modifier once");
            Check(input.Key(first, true, flags) && input.Key(first, false, flags), "stale key-up flags are ignored");
            Check(sink.Events[^2] == (vk, true) && sink.Events[^1] == (vk, false), "modifier up clears its own stale flag");
        }

        var mixedSink = new Sink();
        using var mixed = new RemoteInput(() => new InputTarget(new Rectangle(0, 0, 100, 100)), mixedSink);
        Check(mixed.Key(224, true, 0x40000) && mixed.Key(231, true, 0x140000) &&
            mixed.Key(224, false, 0x100000) && mixed.Key(231, false, 0), "Control and Command overlap");
        Check(mixedSink.Events.SequenceEqual(new[] { ((ushort)0x11, true), ((ushort)0x11, false) }),
            "Control and Command share one Windows modifier");
        Check(mixed.Key(25, true, 0x100000) && mixed.Key(25, false, 0), "flag-only paste chord");
        Check(mixedSink.Events.Skip(2).SequenceEqual(new[] { ((ushort)0x11, true), ((ushort)0x56, true),
            ((ushort)0x11, false), ((ushort)0x56, false) }), "flag-only shortcuts keep their existing ordering");
        mixedSink.Events.Clear();
        Check(mixed.Key(224, true, 0x140000) && mixed.Key(224, false, 0x100000), "Control key with flag-only Command");
        Check(mixedSink.Events.SequenceEqual(new[] { ((ushort)0x11, true) }), "Command flag holds Control after the Control key-up");
        Check(mixed.Key(4, true, 0) && mixed.Key(4, false, 0), "lost modifier release is reconciled by the next key");
        Check(mixedSink.Events.Skip(1).SequenceEqual(new[] { ((ushort)0x11, false), ((ushort)0x41, true), ((ushort)0x41, false) }),
            "cleared flags release the shared modifier before the next key");
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException("Input modifier test failed: " + message);
    }

    private sealed class Sink : IInputSink
    {
        internal readonly List<(ushort, bool)> Events = [];
        public bool Available(InputTarget target, Point? point) => true;
        public bool Move(Point point) => true;
        public bool Mouse(uint flags, int data = 0) => true;
        public bool Key(ushort key, bool down, bool unicode = false) { Events.Add((key, down)); return true; }
    }
}
