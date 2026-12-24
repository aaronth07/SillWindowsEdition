using Microsoft.Win32;

namespace Sill.Windows;

internal enum StartupRegistrationState
{
    Disabled,
    CurrentExecutable,
    OtherCommand
}

internal sealed class StartupRegistration
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Sill for Windows";
    private readonly string command;
    private readonly Func<object?> read;
    private readonly Action<string?> write;

    internal StartupRegistration() : this(
        Environment.ProcessPath ?? throw new InvalidOperationException("The application executable path is unavailable."),
        ReadRegistry, WriteRegistry)
    {
    }

    internal StartupRegistration(string executablePath, Func<object?> read, Action<string?> write)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        if (!Path.IsPathFullyQualified(executablePath) || executablePath.Contains('"'))
            throw new ArgumentException("A valid absolute executable path is required.", nameof(executablePath));
        this.read = read;
        this.write = write;
        command = $"\"{Path.GetFullPath(executablePath)}\" --startup";
    }

    internal StartupRegistrationState GetState()
    {
        object? value = read();
        return value is null ? StartupRegistrationState.Disabled :
            value is string text && string.Equals(text, command, StringComparison.OrdinalIgnoreCase)
                ? StartupRegistrationState.CurrentExecutable : StartupRegistrationState.OtherCommand;
    }

    internal void SetEnabled(bool enabled)
    {
        StartupRegistrationState state = GetState();
        if (state == StartupRegistrationState.OtherCommand)
            throw new InvalidOperationException("Startup is registered for a different command. Remove that registration before changing this setting.");
        if (enabled != (state == StartupRegistrationState.CurrentExecutable))
            write(enabled ? command : null);
    }

    private static object? ReadRegistry()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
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
