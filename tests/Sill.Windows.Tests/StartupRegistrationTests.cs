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
        Check(startup.GetState() == StartupRegistrationState.Disabled, "startup is disabled when its value is absent");
        startup.SetEnabled(true);
        Check((string?)value == $"\"{path}\" --startup", "startup command quotes the executable and passes the startup flag");
        Check(startup.GetState() == StartupRegistrationState.CurrentExecutable, "startup recognizes this executable");
        startup.SetEnabled(true);
        Check(writes == 1, "enabling startup twice does not rewrite its value");
        value = ((string)value!).ToUpperInvariant();
        Check(startup.GetState() == StartupRegistrationState.CurrentExecutable, "startup compares Windows paths without case sensitivity");
        startup.SetEnabled(false);
        Check(value is null && writes == 2, "disabling startup removes the value");
        startup.SetEnabled(false);
        Check(writes == 2, "disabling startup twice does not rewrite its value");
        value = "\"C:\\Other copy\\Sill.exe\" --startup";
        Check(startup.GetState() == StartupRegistrationState.OtherCommand, "a different command is detected");
        foreach (bool enable in new[] { false, true })
        {
            bool rejected = false;
            try { startup.SetEnabled(enable); }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected && writes == 2, "another command is preserved");
        }
        value = 42;
        Check(startup.GetState() == StartupRegistrationState.OtherCommand, "an unexpected registry value is preserved");
        var failing = new StartupRegistration(path, () => null, _ => throw new UnauthorizedAccessException());
        bool propagated = false;
        try { failing.SetEnabled(true); }
        catch (UnauthorizedAccessException) { propagated = true; }
        Check(propagated, "startup write errors reach the caller");
    }
}
