using System.IO.Pipes;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Security.Principal;
using System.Text;
using System.Diagnostics;
using System.ComponentModel;
using System.Reflection;

namespace Sill.Windows;

internal enum AppActivationResult { Activated, DifferentVersion, Unavailable }

internal readonly record struct AppActivationResponse(AppActivationResult Result, Version? ActiveVersion);

internal enum AppLaunchKind : byte { Normal = 1, Viewer = 2, PairDevice = 3, HostSettings = 4, Startup = 5 }

/// <summary>One app per user and settings directory, with user-restricted activation messages.</summary>
internal sealed class AppInstance : IDisposable
{
    private static readonly int BuildVersion = EncodeVersion(typeof(AppInstance).Assembly.GetName().Version!);
    internal static string DisplayVersion { get; } =
        typeof(AppInstance).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(AppInstance).Assembly.GetName().Version!.ToString(3);
    private static int EncodeVersion(Version value) => (value.Major << 20) | (value.Minor << 10) | value.Build;
    private readonly FileStream lease;
    private readonly string pipeName;
    private readonly CancellationTokenSource lifetime = new();
    private Task? listening;
    private bool disposed;

    private AppInstance(FileStream lease, string pipeName) { this.lease = lease; this.pipeName = pipeName; }

    internal static AppInstance? TryAcquire(string stateDirectory)
    {
        string pipeName = PipeName(stateDirectory);
        Directory.CreateDirectory(stateDirectory);
        try
        {
            var lease = new FileStream(Path.Combine(stateDirectory, "instance.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
            return new(lease, pipeName);
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33) { return null; }
    }

    internal static string PipeName(string stateDirectory)
    {
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stateDirectory)).ToUpperInvariant();
        using var identity = WindowsIdentity.GetCurrent();
        var account = identity.User?.Value ?? throw new InvalidOperationException("Windows could not identify this user.");
        return "Sill.Windows." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account + "\n" + directory)));
    }

    internal void Start(Func<AppLaunchKind, bool> activate)
    {
        if (listening is not null) throw new InvalidOperationException("Activation is already listening.");
        listening = Task.Run(async () =>
        {
            while (!lifetime.IsCancellationRequested)
            {
                try
                {
                    using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.WaitForConnectionAsync(lifetime.Token).ConfigureAwait(false);
                    using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    request.CancelAfter(TimeSpan.FromSeconds(2));
                    byte[] command = new byte[2];
                    await pipe.ReadExactlyAsync(command, request.Token).ConfigureAwait(false);
                    byte answer = 0;
                    if (command[1] is >= 1 and <= (byte)AppLaunchKind.Startup)
                    {
                        if (command[0] == 1) answer = 0x56;
                        else if (command[0] == 2)
                        {
                            await pipe.WriteAsync(new byte[] { 0x32 }, request.Token).ConfigureAwait(false);
                            byte[] version = new byte[4];
                            await pipe.ReadExactlyAsync(version, request.Token).ConfigureAwait(false);
                            answer = BinaryPrimitives.ReadInt32BigEndian(version) != BuildVersion ? (byte)0x56
                                : activate((AppLaunchKind)command[1]) ? (byte)0x53 : (byte)0x55;
                        }
                    }
                    await pipe.WriteAsync(new byte[] { answer }, request.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { break; }
                catch (Exception error) when (error is IOException or OperationCanceledException or UnauthorizedAccessException)
                {
                    if (!lifetime.IsCancellationRequested)
                        await Task.Delay(100, lifetime.Token).ConfigureAwait(false);
                }
            }
        });
    }

    internal static async Task<bool> ActivateAsync(string stateDirectory, AppLaunchKind kind, CancellationToken ct = default, bool allowForeground = false) =>
        await RequestActivationAsync(stateDirectory, kind, ct, allowForeground).ConfigureAwait(false) == AppActivationResult.Activated;

    internal static async Task<AppActivationResult> RequestActivationAsync(string stateDirectory, AppLaunchKind kind,
        CancellationToken ct = default, bool allowForeground = false) =>
        (await RequestActivationDetailsAsync(stateDirectory, kind, ct, allowForeground).ConfigureAwait(false)).Result;

    internal static async Task<AppActivationResponse> RequestActivationDetailsAsync(string stateDirectory, AppLaunchKind kind,
        CancellationToken ct = default, bool allowForeground = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName(stateDirectory), PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
            Version? activeVersion = null;
            if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint processId))
            {
                activeVersion = ReadProcessVersion(processId);
                if (allowForeground) AllowSetForegroundWindow(processId);
            }
            await pipe.WriteAsync(new byte[] { 2, (byte)kind }, deadline.Token).ConfigureAwait(false);
            byte[] answer = new byte[1];
            await pipe.ReadExactlyAsync(answer, deadline.Token).ConfigureAwait(false);
            if (answer[0] == 0x32)
            {
                byte[] version = new byte[4];
                BinaryPrimitives.WriteInt32BigEndian(version, BuildVersion);
                await pipe.WriteAsync(version, deadline.Token).ConfigureAwait(false);
                await pipe.ReadExactlyAsync(answer, deadline.Token).ConfigureAwait(false);
            }
            var result = answer[0] switch
            {
                0x53 => AppActivationResult.Activated,
                0x56 or 0 when kind is >= AppLaunchKind.Normal and <= AppLaunchKind.Startup => AppActivationResult.DifferentVersion,
                _ => AppActivationResult.Unavailable
            };
            return new(result, activeVersion);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or UnauthorizedAccessException)
        { return new(AppActivationResult.Unavailable, null); }
    }

    private static Version? ReadProcessVersion(uint processId)
    {
        try
        {
            using var process = Process.GetProcessById(checked((int)processId));
            string? path = process.MainModule?.FileName;
            if (path is null) return null;
            var version = FileVersionInfo.GetVersionInfo(path);
            return new(version.FileMajorPart, version.FileMinorPart, version.FileBuildPart);
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        { return null; }
    }

    internal static string DescribeVersionConflict(Version? activeVersion)
    {
        string active = activeVersion is null ? "Another version of Sill" : $"Sill {activeVersion.ToString(3)}";
        return $"{active} is still running. You opened Sill {DisplayVersion}. " +
            "Right-click the Sill icon in the notification area, choose Quit Sill, then open this build again.";
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);
    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint processId);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lifetime.Cancel();
        try { listening?.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally
        {
            lifetime.Dispose();
            lease.Dispose();
        }
    }
}
