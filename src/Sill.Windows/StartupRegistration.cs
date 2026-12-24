using Microsoft.Win32;

namespace Sill.Windows;

internal enum StartupRegistrationState
{
    Disabled,
    CurrentExecutable,
    OtherCopy,
    BlockedByWindows,
    OtherCommand
}

internal readonly record struct StartupSnapshot(StartupRegistrationState State, string? OtherCommand = null);

internal sealed class StartupRegistration
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovalKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string PolicyKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
    private const string ValueName = "Sill for Windows";
    private const string StartupSuffix = "\" --startup";
    private readonly string command;
    private readonly Func<object?> read;
    private readonly Action<string?> write;
    private readonly Func<bool> blocked;

    internal StartupRegistration() : this(
        Environment.ProcessPath ?? throw new InvalidOperationException("The application executable path is unavailable."),
        ReadRegistry, WriteRegistry, IsBlockedByWindows)
    {
    }

    internal StartupRegistration(string executablePath, Func<object?> read, Action<string?> write, Func<bool>? blocked = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        if (!Path.IsPathFullyQualified(executablePath) || executablePath.Contains('"'))
            throw new ArgumentException("A valid absolute executable path is required.", nameof(executablePath));
        this.read = read;
        this.write = write;
        this.blocked = blocked ?? (() => false);
        command = $"\"{Path.GetFullPath(executablePath)}{StartupSuffix}";
    }

    internal StartupSnapshot Inspect()
    {
        if (blocked()) return new(StartupRegistrationState.BlockedByWindows);
        object? value = read();
        if (value is null) return new(StartupRegistrationState.Disabled);
        if (value is string text)
        {
            if (string.Equals(text, command, StringComparison.OrdinalIgnoreCase))
                return new(StartupRegistrationState.CurrentExecutable);
            // An old portable installation may have already been deleted.
            if (text.Length > StartupSuffix.Length && text.StartsWith('"') &&
                text.EndsWith(StartupSuffix, StringComparison.OrdinalIgnoreCase))
            {
                string path = text[1..^StartupSuffix.Length];
                if (Path.IsPathFullyQualified(path) && path.IndexOfAny(Path.GetInvalidPathChars()) < 0 &&
                    (Path.GetFileName(path).Equals("Sill.Windows.exe", StringComparison.OrdinalIgnoreCase) ||
                     Path.GetFileName(path).Equals("Sill.exe", StringComparison.OrdinalIgnoreCase)))
                    return new(StartupRegistrationState.OtherCopy, text);
            }
        }
        return new(StartupRegistrationState.OtherCommand);
    }

    internal void SetEnabled(bool enabled) => Change(enabled, null);

    internal void UseThisCopy(StartupSnapshot displayed)
    {
        if (displayed.State != StartupRegistrationState.OtherCopy)
            throw new InvalidOperationException("No other copy of Sill was selected.");
        Change(true, displayed);
    }

    private void Change(bool enabled, StartupSnapshot? replacing)
    {
        // Serialize cooperating copies and recheck the command shown before replacing it.
        using var mutex = new Mutex(false, "Sill.Windows.StartupRegistration",
            new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false });
        try
        {
            if (!mutex.WaitOne(0)) throw new InvalidOperationException("Another copy is changing startup.");
        }
        catch (AbandonedMutexException) { /* Ownership transferred. Read the current registration below. */ }
        try
        {
            StartupSnapshot current = Inspect();
            if (replacing.HasValue ? current != replacing.Value :
                current.State is not (StartupRegistrationState.Disabled or StartupRegistrationState.CurrentExecutable))
                throw new InvalidOperationException("The startup registration has changed or is unavailable.");
            var expected = enabled ? StartupRegistrationState.CurrentExecutable : StartupRegistrationState.Disabled;
            if (current.State == expected) return;
            write(enabled ? command : null);
            if (Inspect().State != expected)
                throw new InvalidOperationException("Windows did not retain the startup setting.");
        }
        finally { mutex.ReleaseMutex(); }
    }

    private static bool IsBlockedByWindows()
    {
        using var policy = Registry.CurrentUser.OpenSubKey(PolicyKeyPath);
        using var approval = Registry.CurrentUser.OpenSubKey(ApprovalKeyPath);
        return IsBlocked(policy?.GetValue("DisableCurrentUserRun"), approval?.GetValue(ValueName));
    }

    // Explorer owns StartupApproved. Only accept absent or known enabled states.
    internal static bool IsBlocked(object? policy, object? approval) =>
        policy is not (null or 0) || (approval is not null &&
            (approval is not byte[] { Length: >= 4 } data || BitConverter.ToUInt32(data) is not (2 or 6)));

    private static object? ReadRegistry()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        if (key is null) return null;
        object? value = key.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        // GetValue can return its default for an unsupported registry type.
        if (value is null && !key.GetValueNames().Contains(ValueName, StringComparer.OrdinalIgnoreCase))
            return null;
        return value is string text && key.GetValueKind(ValueName) == RegistryValueKind.String
            ? text : StartupRegistrationState.OtherCommand;
    }

    private static void WriteRegistry(string? value)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true)
            ?? throw new InvalidOperationException("Could not open the startup registry key.");
        if (value is null)
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        else
            key.SetValue(ValueName, value, RegistryValueKind.String);
    }
}
