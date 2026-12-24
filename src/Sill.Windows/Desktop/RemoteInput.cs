using System.Drawing;
using System.Runtime.InteropServices;

namespace Sill.Windows.Desktop;

public sealed record InputTarget(Rectangle Bounds, nint WindowHandle = 0);
public interface IInputSink
{
    bool Available(InputTarget target, Point? point);
    bool Move(Point point);
    bool Mouse(uint flags, int data = 0);
    bool Key(ushort key, bool down, bool unicode = false);
}

/// <summary>Injects input only while the selected source is still interactive.</summary>
public sealed class RemoteInput
{
    private readonly Func<InputTarget?> target;
    private readonly IInputSink sink;
    private readonly HashSet<ushort> heldKeys = [];
    private readonly HashSet<uint> heldButtons = [];
    private readonly object gate = new();
    private double scrollX, scrollY;
    public RemoteInput(Func<InputTarget?> target, IInputSink? sink = null) { this.target = target; this.sink = sink ?? new WindowsInputSink(); }

    internal bool HasHeldInput
    {
        get { lock (gate) return heldKeys.Count != 0 || heldButtons.Count != 0; }
    }

    internal bool HasHeldButtons
    {
        get { lock (gate) return heldButtons.Count != 0; }
    }

    internal bool TargetAcceptsInput()
    {
        lock (gate) return target() is { } current && sink.Available(current, null);
    }

    public bool Pointer(string action, double x, double y)
    {
        lock (gate)
        {
            uint flag = action switch { "move" => 0, "leftDown" => 2, "leftUp" => 4, "rightDown" => 8, "rightUp" => 16, _ => uint.MaxValue };
            if (flag == uint.MaxValue || !TryPoint(x, y, out var t, out var p) || !sink.Available(t, p) || !sink.Move(p)) return false;
            if (flag == 0) return true;
            if (!sink.Mouse(flag)) return false;
            if (flag is 2 or 8) heldButtons.Add(flag); else heldButtons.Remove(flag == 4 ? 2u : 8u);
            return true;
        }
    }
    public bool Scroll(double x, double y, double dx, double dy)
    {
        lock (gate)
        {
            if (!double.IsFinite(dx) || !double.IsFinite(dy) || Math.Abs(dx) > 1 || Math.Abs(dy) > 1 || !TryPoint(x, y, out var t, out var p) || !sink.Available(t, p) || !sink.Move(p)) return false;
            // Windows wheel deltas are 120 units per notch; approximate 100 pixels per notch.
            scrollX += dx * t.Bounds.Width * 1.2; scrollY += dy * t.Bounds.Height * 1.2;
            int horizontal = (int)Math.Truncate(scrollX), vertical = (int)Math.Truncate(scrollY);
            scrollX -= horizontal; scrollY -= vertical;
            return (horizontal == 0 || sink.Mouse(0x1000, -horizontal)) && (vertical == 0 || sink.Mouse(0x800, vertical));
        }
    }
    public bool Key(ushort usage, bool down, ulong modifiers)
    {
        lock (gate)
        {
            var t = target(); ushort vk = HidToVirtualKey(usage);
            if (t is null || vk == 0 || !sink.Available(t, null)) return false;
            // Command maps to Control, matching common application shortcuts on Windows.
            ushort[] mods = [0x10, 0x11, 0x12];
            bool[] desired = [(modifiers & 0x20000) != 0, (modifiers & 0x140000) != 0, (modifiers & 0x80000) != 0];
            for (int i = 0; i < mods.Length; i++)
            {
                if (mods[i] == vk) continue;
                if (desired[i] && !heldKeys.Contains(mods[i])) { if (!sink.Key(mods[i], true)) return false; heldKeys.Add(mods[i]); }
                if (!desired[i] && heldKeys.Remove(mods[i])) sink.Key(mods[i], false);
            }
            if (!sink.Key(vk, down)) return false;
            if (down) heldKeys.Add(vk); else heldKeys.Remove(vk);
            return true;
        }
    }
    public bool Text(string text)
    {
        lock (gate)
        {
            if (text.Length is 0 or > 4096 || target() is not { } current) return false;
            for (int i = 0; i < text.Length; i++)
            {
                if (!sink.Available(current, null)) return false;
                char c = text[i]; ushort key = c switch { '\r' or '\n' => 0x0d, '\t' => 0x09, '\b' => 0x08, _ => 0 };
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                if (!sink.Key(key == 0 ? c : key, true, key == 0) || !sink.Key(key == 0 ? c : key, false, key == 0)) return false;
            }
            return true;
        }
    }
    internal bool Gesture(string gesture, int? fingers)
    {
        if (fingers is not (null or 3 or 4)) return false;
        ushort[] keys = gesture switch
        {
            "swipeUp" => [0x5B, 0x09],            // Task View
            "swipeDown" or "spread" => [0x5B, 0x44], // Show desktop
            "swipeLeft" => [0x5B, 0x11, 0x27],    // Next desktop
            "swipeRight" => [0x5B, 0x11, 0x25],   // Previous desktop
            "pinch" => [0x5B],                    // Start
            _ => []
        };
        lock (gate)
        {
            if (keys.Length == 0 || HasHeldInput || target() is not { } current || !sink.Available(current, null)) return false;
            int count = 0;
            try
            {
                while (count < keys.Length && sink.Key(keys[count], true)) count++;
                return count == keys.Length;
            }
            finally
            {
                while (count > 0) sink.Key(keys[--count], false);
            }
        }
    }
    public void ReleaseAll()
    {
        lock (gate)
        {
            // Releasing an injected key or button is required even after focus changes.
            foreach (var key in heldKeys) sink.Key(key, false);
            foreach (var button in heldButtons) sink.Mouse(button == 2 ? 4u : 16u);
            heldKeys.Clear(); heldButtons.Clear(); scrollX = scrollY = 0;
        }
    }
    private bool TryPoint(double x, double y, out InputTarget t, out Point p)
    {
        t = target()!; p = default;
        if (t is null || t.Bounds.Width <= 0 || t.Bounds.Height <= 0 || !double.IsFinite(x) || !double.IsFinite(y) || x < 0 || x > 1 || y < 0 || y > 1) return false;
        p = new Point(t.Bounds.Left + (int)Math.Round(x * (t.Bounds.Width - 1)), t.Bounds.Top + (int)Math.Round(y * (t.Bounds.Height - 1)));
        return true;
    }
    public static ushort HidToVirtualKey(ushort usage)
    {
        if (usage is >= 4 and <= 29) return (ushort)(0x41 + usage - 4);
        if (usage is >= 30 and <= 38) return (ushort)(0x31 + usage - 30);
        if (usage is >= 58 and <= 69) return (ushort)(0x70 + usage - 58);
        return usage switch { 39 => 0x30, 40 => 0x0d, 41 => 0x1b, 42 => 0x08, 43 => 0x09, 44 => 0x20, 45 => 0xbd, 46 => 0xbb, 47 => 0xdb, 48 => 0xdd, 49 => 0xdc, 51 => 0xba, 52 => 0xde, 53 => 0xc0, 54 => 0xbc, 55 => 0xbe, 56 => 0xbf, 57 => 0x14, 73 => 0x2d, 74 => 0x24, 75 => 0x21, 76 => 0x2e, 77 => 0x23, 78 => 0x22, 79 => 0x27, 80 => 0x25, 81 => 0x28, 82 => 0x26, 224 or 228 => 0x11, 225 or 229 => 0x10, 226 or 230 => 0x12, 227 or 231 => 0x11, _ => 0 };
    }
}

public sealed class WindowsInputSink : IInputSink
{
    public bool Available(InputTarget target, Point? point)
    {
        if (!DesktopSession.IsAvailable) return false;
        if (target.WindowHandle == 0) return true;
        if (Native.GetAncestor(Native.GetForegroundWindow(), 2) != target.WindowHandle) return false;
        return point is null || Native.GetAncestor(Native.WindowFromPoint(new Native.POINT { X = point.Value.X, Y = point.Value.Y }), 2) == target.WindowHandle;
    }
    public bool Move(Point point) => Native.SetCursorPos(point.X, point.Y);
    public bool Mouse(uint flags, int data = 0) => Send(new Native.INPUT { Type = 0, Union = new Native.InputUnion { Mouse = new Native.MOUSEINPUT { Flags = flags, MouseData = unchecked((uint)data) } } });
    public bool Key(ushort key, bool down, bool unicode = false) => Send(new Native.INPUT { Type = 1, Union = new Native.InputUnion { Keyboard = new Native.KEYBDINPUT { Vk = unicode ? (ushort)0 : key, Scan = unicode ? key : (ushort)0, Flags = (unicode ? 4u : 0u) | (down ? 0u : 2u) | (!unicode && key is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2d or 0x2e ? 1u : 0u) } } });
    private static bool Send(Native.INPUT input) => Native.SendInput(1, [input], Marshal.SizeOf<Native.INPUT>()) == 1;
}

internal static partial class Native
{
    [StructLayout(LayoutKind.Sequential)] internal struct INPUT { public uint Type; public InputUnion Union; }
    [StructLayout(LayoutKind.Explicit)] internal struct InputUnion { [FieldOffset(0)] public MOUSEINPUT Mouse; [FieldOffset(0)] public KEYBDINPUT Keyboard; }
    [StructLayout(LayoutKind.Sequential)] internal struct MOUSEINPUT { public int Dx, Dy; public uint MouseData, Flags, Time; public nuint ExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] internal struct KEYBDINPUT { public ushort Vk, Scan; public uint Flags, Time; public nuint ExtraInfo; }
    [DllImport("user32.dll")] internal static extern uint SendInput(uint count, INPUT[] inputs, int size);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] internal static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll")] internal static extern nint WindowFromPoint(POINT point);
}

