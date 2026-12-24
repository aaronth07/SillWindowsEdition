using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using static Sill.Display.DisplayContract;

namespace Sill.Windows.Host;

/// <summary>The service owns a software device only for the duration of this pipe.</summary>
internal sealed class DisplayLease : IDisposable
{
    private NamedPipeClientStream? connection;
    private string? attachedId;

    internal async Task<string> AttachAsync(CancellationToken token)
    {
        if (connection is not null) throw new InvalidOperationException("The display is already attached.");
        var pipe = new NamedPipeClientStream(".", PipeName, PipeAccessRights.ReadWrite, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification, HandleInheritability.None);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            // The service allows up to 30 seconds for first-time driver startup.
            timeout.CancelAfter(TimeSpan.FromSeconds(40));
            await pipe.ConnectAsync(3000, timeout.Token).ConfigureAwait(false);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) || pid == 0 || pid != ServerProcess())
                throw new IOException("Windows could not verify the Sill display service.");
            string id = await RequestAsync(pipe, timeout.Token).ConfigureAwait(false);
            attachedId = id;
            connection = pipe;
            return id;
        }
        catch (Exception e) when (e is TimeoutException or UnauthorizedAccessException or Win32Exception ||
            (e is OperationCanceledException && !token.IsCancellationRequested))
        {
            throw new IOException("The Sill display service is unavailable. Check Host settings > Displays.", e);
        }
        finally { if (connection is null) pipe.Dispose(); }
    }

    internal static async Task<string> RequestAsync(Stream pipe, CancellationToken token)
    {
        byte[] message = new byte[1] { 1 };
        await pipe.WriteAsync(message, token).ConfigureAwait(false);
        await pipe.ReadExactlyAsync(message, token).ConfigureAwait(false);
        if (message[0] == 0)
        {
            await pipe.ReadExactlyAsync(message, token).ConfigureAwait(false);
            if (message[0] is 7 or 8)
            {
                byte[] status = new byte[4];
                await pipe.ReadExactlyAsync(status, token).ConfigureAwait(false);
                string stage = message[0] == 7 ? "create the virtual display" : "connect the virtual display";
                throw new IOException($"Windows could not {stage} (0x{BitConverter.ToUInt32(status):X8}).");
            }
            throw new IOException(message[0] switch
            {
                2 => "Virtual displays require the Windows account that set up this PC, signed in at the console.",
                3 => "Windows could not start the virtual display driver.",
                4 => "Windows took too long to connect the virtual display.",
                5 => "Virtual Display Driver needs its default single display configuration. Check the driver settings.",
                6 => "Windows selected a different display driver. Check the installed Virtual Display Driver version.",
                9 => "Windows returned an unexpected display identifier.",
                10 => "The virtual display is already reserved. Check that the previous session has ended.",
                _ => "The display service could not accept this request."
            });
        }
        if (message[0] > 200) throw new IOException("Invalid display identifier.");
        var id = new byte[message[0]];
        await pipe.ReadExactlyAsync(id, token).ConfigureAwait(false);
        string value = Encoding.ASCII.GetString(id);
        if (!value.StartsWith(@"SWD\SillDisplay\", StringComparison.OrdinalIgnoreCase) ||
            value.Length <= @"SWD\SillDisplay\".Length || id.Any(b => b is < 32 or > 126))
            throw new IOException("Unexpected display identifier.");
        return value;
    }

    internal async ValueTask ReleaseAsync()
    {
        bool firstAttempt = connection is not null;
        if (connection is { } pipe)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var message = new byte[1];
                await pipe.WriteAsync(message, timeout.Token).ConfigureAwait(false);
                await pipe.ReadExactlyAsync(message, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException) { }
            finally { Dispose(); }
        }
        // An acknowledgement or a closed pipe does not imply PnP removal has
        // completed. Keep the identifier for the next attempt if it times out.
        if (attachedId is { } pending)
        {
            bool removed = await ConfirmRemovalAsync(() => Removed(pending), firstAttempt).ConfigureAwait(false);
            if (!removed) throw new IOException("Windows is still removing the temporary display.");
        }
        attachedId = null;
    }

    internal static ValueTask<bool> ConfirmRemovalAsync(Func<bool> removed, bool firstAttempt,
        TimeProvider? clock = null, Func<TimeSpan, ValueTask>? delay = null) => firstAttempt
        ? WaitForRemovalAsync(removed, clock, delay) : ValueTask.FromResult(removed());

    private static async ValueTask<bool> WaitForRemovalAsync(Func<bool> removed,
        TimeProvider? clock = null, Func<TimeSpan, ValueTask>? delay = null)
    {
        clock ??= TimeProvider.System;
        delay ??= static duration => new ValueTask(Task.Delay(duration));
        long start = clock.GetTimestamp();
        var timeout = TimeSpan.FromSeconds(5);
        while (true)
        {
            if (removed()) return true;
            var remaining = timeout - clock.GetElapsedTime(start);
            if (remaining <= TimeSpan.Zero) return false;
            await delay(remaining < TimeSpan.FromMilliseconds(50) ? remaining : TimeSpan.FromMilliseconds(50))
                .ConfigureAwait(false);
        }
    }

    private static bool Removed(string id) => CM_Locate_DevNodeW(out _, id, 0) == 13; // CR_NO_SUCH_DEVNODE

    public void Dispose() => Interlocked.Exchange(ref connection, null)?.Dispose();

    internal static uint ServerProcess()
    {
        nint manager = OpenSCManagerW(null, null, 1);
        if (manager == 0) return 0;
        try
        {
            nint service = OpenServiceW(manager, ServiceName, 4);
            if (service == 0) return 0;
            try
            {
                var data = new uint[9]; // SERVICE_STATUS_PROCESS
                return QueryServiceStatusEx(service, 0, data, 9 * sizeof(uint), out _) && data[1] == 4 ? data[7] : 0;
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint process);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CM_Locate_DevNodeW(out uint node, string id, uint flags);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint OpenSCManagerW(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint OpenServiceW(nint manager, string name, uint access);
    [DllImport("advapi32.dll")] private static extern bool QueryServiceStatusEx(nint service, uint level, [Out] uint[] data, uint length, out uint required);
    [DllImport("advapi32.dll")] private static extern bool CloseServiceHandle(nint handle);
}
