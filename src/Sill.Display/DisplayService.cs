using System;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Sill.Display;

internal sealed class DisplayService : ServiceBase
{
    private const byte InvalidRequest = 1, AccessDenied = 2, CreationFailed = 3, TimedOut = 4;
    private const byte SettingsConflict = 5, DriverMismatch = 6;
    private const byte StartFailed = 7, EnumerationFailed = 8, InvalidDeviceId = 9, ReservationFailed = 10;
    private readonly SecurityIdentifier owner;
    private readonly object gate = new();
    private readonly CancellationTokenSource stopping = new();
    private CancellationTokenSource? lease;
    private uint session;
    private Task? worker;

    internal DisplayService(SecurityIdentifier owner)
    {
        this.owner = owner ?? throw new ArgumentNullException(nameof(owner));
        ServiceName = DisplayContract.ServiceName;
        CanHandleSessionChangeEvent = true;
        CanShutdown = true;
        AutoLog = false;
    }

    protected override void OnStart(string[] args)
    {
        var listener = CreateListener();
        worker = Task.Run(() => ListenAsync(listener, stopping.Token));
    }

    protected override void OnStop()
    {
        stopping.Cancel();
        worker?.Wait(TimeSpan.FromSeconds(5));
    }

    protected override void OnShutdown() => OnStop();

    protected override void OnSessionChange(SessionChangeDescription change)
    {
        lock (gate)
        {
            if (lease != null && (session != WTSGetActiveConsoleSessionId() ||
                (session == change.SessionId && (change.Reason == SessionChangeReason.ConsoleDisconnect ||
                                                 change.Reason == SessionChangeReason.SessionLogoff))))
                lease.Cancel();
        }
    }

    private async Task ListenAsync(NamedPipeServerStream? listener, CancellationToken stop)
    {
        while (true)
        {
            try
            {
                // Closing the server end preserves buffered replies. Disconnect would
                // discard unread data, and WaitForPipeDrain could block service stop.
                using var pipe = listener ?? CreateListener();
                listener = null;
                await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
                using var client = CancellationTokenSource.CreateLinkedTokenSource(stop);
                try
                {
                    await ServeAsync(pipe, client).ConfigureAwait(false);
                }
                finally
                {
                    lock (gate)
                        lease = null;
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { } // Timeout or session cancellation.
            catch (IOException) { } // Client disconnected.
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
            catch (Win32Exception)
            {
                // A previous client may still hold its end of the sole pipe instance.
                if (stop.WaitHandle.WaitOne(500))
                    return;
            }
            if (stop.IsCancellationRequested)
                return;
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationTokenSource client)
    {
        var token = client.Token;
        var request = new byte[1];
        // Framework PipeStream can inherit Stream.ReadAsync, which checks
        // cancellation only before starting the read. Close pending I/O as well.
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            using var abort = deadline.Token.Register(pipe.Dispose);
            deadline.CancelAfter(2000);
            if (await pipe.ReadAsync(request, 0, 1, deadline.Token).ConfigureAwait(false) == 0)
                return;
        }
        using var cancel = token.Register(pipe.Dispose);
        token.ThrowIfCancellationRequested();
        if (request[0] != 1 || !Authorize(pipe, client))
        {
            await FailAsync(pipe, request[0] == 1 ? AccessDenied : InvalidRequest, token).ConfigureAwait(false);
            return;
        }

        var close = new byte[1];
        var disconnected = pipe.ReadAsync(close, 0, 1, token);
        token.ThrowIfCancellationRequested();
        if (disconnected.IsCompleted)
        {
            if (await disconnected.ConfigureAwait(false) == 1 && close[0] == 0)
                await pipe.WriteAsync(new byte[1], 0, 1, token).ConfigureAwait(false);
            return;
        }

        bool settingsAllowed = DriverProbe.SingleMonitor();
        if (!settingsAllowed || !DeviceRemoval.Prepare())
        {
            await FailAsync(pipe, settingsAllowed ? ReservationFailed : SettingsConflict, token).ConfigureAwait(false);
            return;
        }
        token.ThrowIfCancellationRequested();
        byte error = 0;
        var monitor = new SoftwareMonitor();
        var ready = monitor.InstanceId;
        bool attempted = false;
        try
        {
            using (monitor)
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                var timeout = Task.Delay(30000, deadline.Token);
                await Task.WhenAny(ready, disconnected, timeout).ConfigureAwait(false);
                if (ready.Status == TaskStatus.RanToCompletion && ready.Result is string id && EncodeId(id) is byte[] reply)
                {
                    attempted = true;
                    error = DeviceRemoval.Remember(id)
                        ? await WaitForDriverAsync(id, disconnected, timeout).ConfigureAwait(false)
                        : InvalidDeviceId;
                    if (error == 0 && !disconnected.IsCompleted)
                        await pipe.WriteAsync(reply, 0, reply.Length, token).ConfigureAwait(false);
                }
                else error = timeout.IsCompleted ? TimedOut :
                    monitor.StartResult < 0 ? StartFailed :
                    monitor.CallbackResult < 0 ? EnumerationFailed : CreationFailed;
                deadline.Cancel();
                token.ThrowIfCancellationRequested();
                if (disconnected.IsCompleted || error == 0)
                {
                    if (await disconnected.ConfigureAwait(false) != 1 || close[0] != 0) return;
                    error = 0;
                }
            }
        }
        finally
        {
            // SwDeviceClose waits for a racing callback. Even if the client has
            // gone, save its actual PnP ID before accepting another connection.
            if (!attempted && ready.Status == TaskStatus.RanToCompletion && ready.Result is string late &&
                EncodeId(late) != null) DeviceRemoval.Remember(late);
        }

        if (error == StartFailed || error == EnumerationFailed)
        {
            // Only return the Windows status. Keep local device identifiers out of errors.
            var status = error == StartFailed ? monitor.StartResult : monitor.CallbackResult;
            var failure = new byte[6];
            failure[1] = error;
            BitConverter.GetBytes(status).CopyTo(failure, 2);
            await pipe.WriteAsync(failure, 0, failure.Length, token).ConfigureAwait(false);
        }
        else if (error != 0)
            await FailAsync(pipe, error, token).ConfigureAwait(false);
        else
            await pipe.WriteAsync(new byte[1], 0, 1, token).ConfigureAwait(false);
    }

    internal static async Task<byte> WaitForDriverAsync(string id, Task disconnected, Task timeout)
    {
        while (!disconnected.IsCompleted && !timeout.IsCompleted)
        {
            switch (DriverProbe.Inspect(id))
            {
                case DriverState.Rejected: return DriverMismatch;
                case DriverState.Ready: return 0;
            }
            await Task.WhenAny(disconnected, timeout, Task.Delay(100)).ConfigureAwait(false);
        }
        return TimedOut;
    }

    private bool Authorize(NamedPipeServerStream pipe, CancellationTokenSource client)
    {
        bool matches = false;
        pipe.RunAsClient(() =>
        {
            using var identity = WindowsIdentity.GetCurrent(true);
            matches = owner.Equals(identity?.User);
        });
        if (!matches || !GetNamedPipeClientSessionId(pipe.SafePipeHandle, out uint id))
            return false;
        lock (gate)
        {
            if (id == 0 || id == uint.MaxValue || id != WTSGetActiveConsoleSessionId())
                return false;
            session = id;
            lease = client;
            return true;
        }
    }

    private static Task FailAsync(NamedPipeServerStream pipe, byte error, CancellationToken token) =>
        pipe.WriteAsync(new byte[] { 0, error }, 0, 2, token);

    private static byte[]? EncodeId(string? id)
    {
        if (id == null || id.Length == 0 || id.Length > 200)
            return null;
        foreach (char c in id)
            if (c < ' ' || c > '~')
                return null;
        var reply = new byte[id.Length + 1];
        reply[0] = (byte)id.Length;
        Encoding.ASCII.GetBytes(id, 0, id.Length, reply, 1);
        return reply;
    }

    private NamedPipeServerStream CreateListener()
    {
        const uint duplex = 3, firstInstance = 0x80000, overlapped = 0x40000000, rejectRemote = 8;
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        var descriptor = GCHandle.Alloc(security.GetSecurityDescriptorBinaryForm(), GCHandleType.Pinned);
        try
        {
            var attributes = new SecurityAttributes
            {
                Size = Marshal.SizeOf<SecurityAttributes>(),
                Descriptor = descriptor.AddrOfPinnedObject()
            };
            var handle = CreateNamedPipeW(@"\\.\pipe\" + DisplayContract.PipeName,
                duplex | firstInstance | overlapped, rejectRemote, 1, 512, 512, 0, ref attributes);
            try
            {
                if (handle.IsInvalid)
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                return new NamedPipeServerStream(PipeDirection.InOut, true, false, handle);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }
        finally
        {
            descriptor.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        internal int Size;
        internal IntPtr Descriptor;
        internal int InheritHandle;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipeW(string name, uint access, uint mode,
        uint instances, uint output, uint input, uint timeout, ref SecurityAttributes attributes);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint sessionId);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint WTSGetActiveConsoleSessionId();
}
