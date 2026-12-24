namespace Sill.Windows.Viewer;

// Hardware key events use USB HID usages and the same modifier bits as Sill on iOS.
internal sealed class ViewerKeyboard
{
    internal const ulong Shift = 1UL << 17, Control = 1UL << 18, Option = 1UL << 19, Command = 1UL << 20;
    private const ushort Backspace = 42, LeftControl = 224, RightControl = 228;
    private readonly Dictionary<ushort, ushort> held = [];
    private bool deletingWord;
    internal int Count => held.Count;

    internal bool Process(ushort key, bool down, ulong modifiers, bool windows, bool mapCommand,
        bool wordDelete, Action<ushort, bool, ulong> send)
    {
        // The Windows host maps Sill Command shortcuts to Windows Ctrl,
        // including clipboard paste ordering. Keep that wire format intact.
        bool command = windows || mapCommand;
        bool control = (modifiers & Control) != 0;
        ulong flags = command && control ? (modifiers & ~Control) | Command : modifiers;
        ushort usage;
        if (down)
        {
            if (!held.TryGetValue(key, out usage))
            {
                usage = command && key is (LeftControl or RightControl) ? (ushort)(key + 3) : key;
                held.Add(key, usage);
            }
        }
        else if (!held.Remove(key, out usage)) return false;

        bool replace = !windows && wordDelete && control && key == Backspace && down;
        if (deletingWord && key is (LeftControl or RightControl) && !down) return true;
        if (deletingWord && key == Backspace && !down)
        {
            send(usage, false, flags & ~(Control | Command));
            deletingWord = false;
            if (control) SendControls(true, flags, send);
            return true;
        }
        if (replace)
        {
            // A physical modifier key was sent before Backspace. Lift it on
            // the Mac so Option is the only modifier added by this shortcut.
            if (!deletingWord) SendControls(false, flags & ~(Control | Command), send);
            deletingWord = true;
            flags = (flags & ~(Control | Command)) | Option;
        }
        else if (deletingWord)
        {
            deletingWord = false;
            if (control) SendControls(true, flags, send);
        }
        send(usage, down, flags);
        return true;
    }

    private void SendControls(bool down, ulong flags, Action<ushort, bool, ulong> send)
    {
        if (held.TryGetValue(LeftControl, out var left)) send(left, down, flags);
        if (held.TryGetValue(RightControl, out var right)) send(right, down, flags);
    }

    internal void Release(Action<ushort, bool, ulong> send)
    {
        foreach (var (key, usage) in held)
            if (!deletingWord || key is not (LeftControl or RightControl)) send(usage, false, 0);
        Clear();
    }

    internal void Clear()
    {
        held.Clear();
        deletingWord = false;
    }
}
