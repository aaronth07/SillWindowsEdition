using Sill.Windows;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class StartupRegistrationTests
{
    internal static void Run()
    {
        object? value = null;
        int writes = 0;
        string path = Path.Combine(Path.GetTempPath(), "Sill test folder", "Sill.exe");
        var startup = new StartupRegistration(path, () => value, text => { value = text; writes++; });
        Check(startup.Inspect().State == StartupRegistrationState.Disabled, "startup is disabled when its value is absent");
        startup.SetEnabled(true);
        Check((string?)value == $"\"{path}\" --startup", "startup command quotes the executable and passes the startup flag");
        Check(startup.Inspect().State == StartupRegistrationState.CurrentExecutable, "startup recognizes this executable");
        startup.SetEnabled(true);
        Check(writes == 1, "enabling startup twice does not rewrite its value");
        value = ((string)value!).ToUpperInvariant();
        Check(startup.Inspect().State == StartupRegistrationState.CurrentExecutable, "startup compares Windows paths without case sensitivity");
        startup.SetEnabled(false);
        Check(value is null && writes == 2, "disabling startup removes the value");
        startup.SetEnabled(false);
        Check(writes == 2, "disabling startup twice does not rewrite its value");
        static void Reject(Action change, string reason)
        {
            try { change(); }
            catch (InvalidOperationException) { return; }
            Check(false, reason);
        }

        string old = $"\"{Path.Combine(Path.GetTempPath(), "Old version", "Sill.Windows.exe")}\" --startup";
        value = old;
        StartupSnapshot displayed = startup.Inspect();
        Check(displayed.State == StartupRegistrationState.OtherCopy, "a missing old installation can be replaced");
        Reject(() => startup.SetEnabled(false), "a toggle cannot remove another copy");
        Reject(() => startup.SetEnabled(true), "a toggle cannot replace another copy");
        Check(writes == 2, "the other copy is unchanged until explicitly selected");
        value = old.Replace("Sill.Windows.exe", "Sill.exe");
        Check(startup.Inspect().State == StartupRegistrationState.OtherCopy, "another Sill command is recognized");
        Reject(() => startup.UseThisCopy(displayed), "a different copy registered since refresh is preserved");
        value = null;
        Reject(() => startup.UseThisCopy(displayed), "a removed registration is not recreated");
        foreach (object unrelated in new object[] { 42, old + " --viewer", old.Replace("Sill.Windows.exe", "Other.exe"),
            "\"Sill.exe\" --startup", "\" --startup", old.Replace("Sill.Windows.exe", "Other.exe\" \"Sill.Windows.exe") })
        {
            value = unrelated;
            Check(startup.Inspect().State == StartupRegistrationState.OtherCommand, "unexpected startup command is protected");
            Reject(() => startup.UseThisCopy(displayed), "an unrelated command cannot be overwritten");
            Reject(() => startup.UseThisCopy(startup.Inspect()), "a replacement requires an existing Sill copy");
        }
        Check(writes == 2, "stale and unrelated entries are preserved");
        value = old;
        var blocked = new StartupRegistration(path, () => value, _ => writes++, () => true);
        Check(blocked.Inspect().State == StartupRegistrationState.BlockedByWindows, "Windows restriction is shown");
        Reject(() => blocked.UseThisCopy(displayed), "a Windows restriction cannot be overridden");
        Reject(() => blocked.SetEnabled(true), "a toggle cannot override Windows startup restrictions");
        Check(writes == 2, "no startup changes while blocked");
        Check(!StartupRegistration.IsBlocked(null, null) && !StartupRegistration.IsBlocked(0, BitConverter.GetBytes(2)) &&
            !StartupRegistration.IsBlocked(null, BitConverter.GetBytes(6)), "Windows allows startup");
        Check(StartupRegistration.IsBlocked(1, null) && StartupRegistration.IsBlocked(null, BitConverter.GetBytes(3)) &&
            StartupRegistration.IsBlocked(null, BitConverter.GetBytes(7)) && StartupRegistration.IsBlocked(null, new byte[1]),
            "policy, disabled or malformed startup approval prevent changes");
        var ignored = new StartupRegistration(path, () => value, _ => { });
        Reject(() => ignored.UseThisCopy(displayed), "failed replacement is detected on readback");
        startup.UseThisCopy(displayed);
        Check(writes == 3 && (string?)value == $"\"{path}\" --startup", "replacement writes this copy once without deleting first");
        Reject(() => ignored.SetEnabled(false), "failed removal is detected on readback");
        var failing = new StartupRegistration(path, () => null, _ => throw new UnauthorizedAccessException());
        bool propagated = false;
        try { failing.SetEnabled(true); }
        catch (UnauthorizedAccessException) { propagated = true; }
        Check(propagated, "startup write errors reach the caller");
    }
}
