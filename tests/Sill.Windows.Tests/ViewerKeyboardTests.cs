using Sill.Windows.Viewer;
using static Sill.Windows.Tests.ProtocolTests;
using static Sill.Windows.Viewer.ViewerKeyboard;

namespace Sill.Windows.Tests;

internal static class ViewerKeyboardTests
{
    internal static void Run()
    {
        foreach (var windows in new[] { false, true })
        foreach (var swap in new[] { true, false })
        foreach (var word in new[] { true, false })
        foreach (ushort ctrl in new ushort[] { 224, 228 })
        {
            var keyboard = new ViewerKeyboard();
            var sent = new List<(ushort Usage, bool Down, ulong Modifiers)>();
            void Send(ushort usage, bool down, ulong flags) => sent.Add((usage, down, flags));
            bool Key(ushort usage, bool down, ulong flags = ViewerKeyboard.Control) =>
                keyboard.Process(usage, down, flags, windows, swap, word, Send);
            ushort mapped = swap || windows ? (ushort)(ctrl + 3) : ctrl;
            ulong mask = swap || windows ? Command : ViewerKeyboard.Control;
            bool replace = !windows && word;
            Key(ctrl, true);
            Check(sent[^1] == (mapped, true, mask), "Ctrl is sent as the selected physical modifier");
            Key(42, true);
            Key(42, true);
            Key(42, false);
            Check(sent.Count(e => e is { Usage: 42, Down: true } && e.Modifiers == (replace ? Option : mask)) == 2,
                "Ctrl+Backspace repeats with the selected modifier");
            if (replace) Check(sent[1] == (mapped, false, 0UL) && sent[4] == (42, false, 0UL) &&
                sent[5] == (mapped, true, mask), "the original modifier is suspended and restored around Option+Backspace");
            Key(25, true);
            Check(sent[^1] == (25, true, mask), "Ctrl+V still follows the independent mapping after deleting a word");
            Key(25, false);
            Key(ctrl, false, 0);
            Check(keyboard.Count == 0 && !Key(ctrl, false, 0), "modifier release is delivered exactly once");

            sent.Clear();
            Key(ctrl, true);
            Key(42, true, ViewerKeyboard.Control | Shift);
            Key(ctrl, false, Shift);
            Key(42, false, Shift);
            Check(sent.Single(e => e is { Usage: 42, Down: true }).Modifiers == ((replace ? Option : mask) | Shift) &&
                sent.Count(e => e.Usage == mapped && e.Down) == 1 && keyboard.Count == 0, "no stuck modifier on early Ctrl release");
            Key(42, true, 0);
            Check(sent[^1] == (42, true, 0UL), "plain Backspace is unchanged");
            keyboard.Release(Send);
            Key(ctrl, true);
            Key(42, true);
            keyboard.Release(Send);
            Check(keyboard.Count == 0 && !Key(42, false, 0), "focus loss clears a held word deletion");
        }
        HostModifierSequences();
        Console.WriteLine("PASS independent Mac shortcuts, Windows hosts, repeat, paste and modifier release.");
    }

    // Model KeyStrokes.key's modifier reconciliation so assertions include the Mac host's
    // held modifiers, rather than checking the transmitted flags in isolation.
    private static void HostModifierSequences()
    {
        foreach (bool mapCommand in new[] { false, true })
        {
            var keyboard = new ViewerKeyboard();
            var host = new HashSet<ushort>();
            var strokes = new List<(ushort Usage, bool Down, ulong Flags)>();
            static ulong Modifier(ushort key) => key switch
            {
                224 or 228 => ViewerKeyboard.Control, 225 or 229 => Shift,
                226 or 230 => Option, 227 or 231 => Command, _ => 0
            };
            ulong Held() => host.Aggregate(0UL, (flags, key) => flags | Modifier(key));
            void Send(ushort usage, bool down, ulong flags)
            {
                host.RemoveWhere(key => key != usage && Modifier(key) != 0 && (flags & Modifier(key)) == 0);
                if (down) host.Add(usage); else host.Remove(usage);
                strokes.Add((usage, down, Modifier(usage) != 0 || !down ? Held() : flags | Held()));
            }
            void Key(ushort key, bool down, ulong flags) =>
                keyboard.Process(key, down, flags, false, mapCommand, true, Send);
            ulong ctrl = mapCommand ? Command : ViewerKeyboard.Control;
            ushort left = mapCommand ? (ushort)227 : (ushort)224;
            ushort right = mapCommand ? (ushort)231 : (ushort)228;

            Key(224, true, ViewerKeyboard.Control);
            Key(228, true, ViewerKeyboard.Control);
            Key(225, true, ViewerKeyboard.Control | Shift);
            Key(42, true, ViewerKeyboard.Control | Shift);
            Check(strokes[^1] == (42, true, Option | Shift), "word deletion preserves Shift without Ctrl or Command");
            Check(!host.Contains(left) && !host.Contains(right), "both Ctrl keys are suspended on the host");
            Key(224, false, ViewerKeyboard.Control | Shift);
            Key(42, true, ViewerKeyboard.Control | Shift);
            Check(strokes[^1] == (42, true, Option | Shift), "word deletion repeats after one Ctrl is released");
            Key(42, false, ViewerKeyboard.Control | Shift);
            Check(!host.Contains(left) && host.Contains(right) && Held() == (ctrl | Shift),
                "only the remaining Ctrl key is restored");
            Key(225, false, ViewerKeyboard.Control);
            Key(25, true, ViewerKeyboard.Control);
            Check(strokes[^1] == (25, true, ctrl), "paste keeps its mapped modifier after word deletion");
            Key(25, false, ViewerKeyboard.Control);
            Key(228, false, 0);
            Check(host.Count == 0 && keyboard.Count == 0, "all keys release after paste");

            Key(224, true, ViewerKeyboard.Control);
            Key(42, true, ViewerKeyboard.Control);
            Key(225, true, ViewerKeyboard.Control | Shift);
            Check(strokes[^1] == (225, true, ctrl | Shift), "Shift interrupts word deletion with Ctrl restored");
            Key(42, true, ViewerKeyboard.Control | Shift);
            Check(strokes[^1] == (42, true, Option | Shift), "repeat resumes word deletion after Shift is pressed");
            keyboard.Release(Send);
            Check(host.Count == 0 && keyboard.Count == 0, "cancelling a deletion releases host and client keys");

            Key(224, true, ViewerKeyboard.Control);
            Key(42, true, ViewerKeyboard.Control);
            Key(25, true, ViewerKeyboard.Control);
            Check(strokes[^1] == (25, true, ctrl), "paste during held Backspace restores Ctrl");
            keyboard.Release(Send);
            Check(host.Count == 0 && keyboard.Count == 0, "switching away releases a deletion interrupted by paste");
        }
    }
}
