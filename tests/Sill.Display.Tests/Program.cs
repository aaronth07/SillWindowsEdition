using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Sill.Display;

namespace Sill.Display
{
    internal static class DisplayContract
    {
        internal const string ServiceName = "SillDisplayTest";
        internal static string PipeName = "Sill.Display.Tests." + Guid.NewGuid().ToString("N");
    }

    internal sealed class SoftwareMonitor : IDisposable
    {
        internal static int Created, Disposed;
        internal static TaskCompletionSource<string?> Next = NewSource();
        internal SoftwareMonitor() { Interlocked.Increment(ref Created); }
        internal static int StartStatus, CallbackStatus;
        internal int StartResult => StartStatus;
        internal int CallbackResult => CallbackStatus;
        internal Task<string?> InstanceId => Next.Task;
        internal static string? OnClose;
        public void Dispose()
        {
            if (OnClose != null) Next.TrySetResult(OnClose);
            Interlocked.Increment(ref Disposed);
        }
        internal static TaskCompletionSource<string?> NewSource() =>
            new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        internal static void Reset() { Created = Disposed = StartStatus = CallbackStatus = 0; Next = NewSource(); OnClose = null; }
    }

    internal static class DriverProbe
    {
        internal static bool Allowed;
        internal static volatile DriverState State;
        internal static int Inspected;
        internal static bool SingleMonitor() => Allowed;
        internal static DriverState Inspect(string id) { Interlocked.Increment(ref Inspected); return State; }
    }

    internal static class DeviceRemoval
    {
        internal static readonly List<string> Recorded = new List<string>();
        internal static bool Result = true;
        internal static bool CanReserve = true;
        internal static bool Prepare() => CanReserve;
        internal static bool Remember(string id) { lock (Recorded) Recorded.Add(id); return Result; }
    }
}

internal static class Program
{
    private static readonly MethodInfo Serve = typeof(DisplayService).GetMethod("ServeAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static async Task WithTimeout(Task task, string operation)
    {
        if (await Task.WhenAny(task, Task.Delay(5000)) != task) throw new TimeoutException(operation);
        await task;
    }
    private static async Task<byte[]> Read(NamedPipeClientStream client, int count)
    {
        var result = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            int n = await client.ReadAsync(result, offset, count - offset);
            if (n == 0) throw new EndOfStreamException();
            offset += n;
        }
        return result;
    }
    private sealed class Connection : IDisposable
    {
        internal readonly NamedPipeServerStream Server;
        internal readonly NamedPipeClientStream Client;
        internal readonly CancellationTokenSource Stop = new CancellationTokenSource();
        internal readonly DisplayService Service;
        internal Task Serving = Task.CompletedTask;
        internal Connection(SecurityIdentifier owner)
        {
            var name = "Sill.Display.Tests." + Guid.NewGuid().ToString("N");
            Service = new DisplayService(owner);
            if (owner.Equals(WindowsIdentity.GetCurrent().User))
            {
                DisplayContract.PipeName = name;
                Server = (NamedPipeServerStream)typeof(DisplayService).GetMethod("CreateListener", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Service, null)!;
            }
            else
                Server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            Client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Impersonation);
        }
        internal async Task Start()
        {
            var accepting = Server.WaitForConnectionAsync();
            Client.Connect(5000);
            await WithTimeout(accepting, "connect");
            Serving = (Task)Serve.Invoke(Service, new object[] { Server, Stop })!;
        }
        internal async Task Send(byte value) { await Client.WriteAsync(new[] { value }, 0, 1); await Client.FlushAsync(); }
        internal async Task<byte[]> Receive(int count)
        {
            var read = Read(Client, count);
            await WithTimeout(read, "read reply");
            return await read;
        }
        public void Dispose() { Stop.Cancel(); Client.Dispose(); Server.Dispose(); Service.Dispose(); Stop.Dispose(); }
    }
    private static void Reset()
    {
        SoftwareMonitor.Reset();
        DriverProbe.Allowed = true;
        DriverProbe.State = DriverState.Ready;
        DriverProbe.Inspected = 0;
        lock (DeviceRemoval.Recorded) DeviceRemoval.Recorded.Clear();
        DeviceRemoval.CanReserve = DeviceRemoval.Result = true;
    }
    private static async Task Run()
    {
        CheckReceipt();
        CheckSetupReceipt();
        Check(await DisplayService.WaitForDriverAsync("unused", Task.Delay(-1), Task.CompletedTask) == 4,
            "driver deadline");
        static Stream Data(string content) => new MemoryStream(Encoding.UTF8.GetBytes(content));
        Check(DriverPolicy.SingleMonitor(_ => null), "driver default");
        Check(DriverPolicy.SingleMonitor(name => name.EndsWith(".xml") ? Data("<vdd><count>1</count></vdd>") : Data("2")), "XML takes precedence");
        Check(!DriverPolicy.SingleMonitor(_ => Data("<vdd><count>2</count></vdd>")), "multiple monitors in XML");
        Check(!DriverPolicy.SingleMonitor(name => name.EndsWith(".txt") ? Data("3\n1920,1080,60") : null), "legacy monitor count");
        Check(DriverPolicy.Check(0, () => throw new Exception(), _ => false) == DriverState.Starting, "enumeration precedes startup");
        Check(DriverPolicy.Check(8, () => null, _ => true) == DriverState.Rejected, "unreadable active INF");
        Check(DriverPolicy.Check(8, () => "oem1.inf", n => n == "oem2.inf") == DriverState.Rejected, "different selected INF");
        Check(DriverPolicy.Check(8, () => "oem1.inf", n => n == "oem1.inf") == DriverState.Ready, "selected pinned INF");
        var current = WindowsIdentity.GetCurrent().User!;
        Reset();
        using (var c = new Connection(current))
        {
            DriverProbe.Allowed = false;
            await c.Start(); await c.Send(1);
            var reply = await c.Receive(2);
            Check(reply[0] == 0 && reply[1] == 5 && SoftwareMonitor.Created == 0, "settings conflict before enumeration");
            await WithTimeout(c.Serving, "settings conflict");
        }
        Reset();
        using (var c = new Connection(current))
        {
            DeviceRemoval.CanReserve = false;
            await c.Start(); await c.Send(1);
            var reply = await c.Receive(2);
            Check(reply[0] == 0 && reply[1] == 10 && SoftwareMonitor.Created == 0, "occupied instance denied before creation");
            await WithTimeout(c.Serving, "reservation conflict");
        }
        foreach (byte failure in new byte[] { 7, 8 })
        {
            Reset();
            using var c = new Connection(current);
            const int status = unchecked((int)0x8007007E);
            if (failure == 7) SoftwareMonitor.StartStatus = status;
            else SoftwareMonitor.CallbackStatus = status;
            await c.Start(); await c.Send(1); SoftwareMonitor.Next.SetResult(null);
            var reply = await c.Receive(6);
            Check(reply[0] == 0 && reply[1] == failure && BitConverter.ToInt32(reply, 2) == status,
                "Windows status and creation stage returned to the client");
            await WithTimeout(c.Serving, "creation failure");
            Check(SoftwareMonitor.Disposed == 1 && DeviceRemoval.Recorded.Count == 0, "failed creation cleanup");
        }
        Reset();
        using (var c = new Connection(current))
        {
            DriverProbe.State = DriverState.Rejected;
            await c.Start(); await c.Send(1); SoftwareMonitor.Next.SetResult(@"SWD\Test\Monitor");
            var reply = await c.Receive(2);
            Check(reply[0] == 0 && reply[1] == 6, "unexpected driver denied");
            await WithTimeout(c.Serving, "driver mismatch");
            Check(SoftwareMonitor.Disposed == 1 && DeviceRemoval.Recorded.Count == 1, "mismatch retained receipt");
        }
        Reset();
        using (var c = new Connection(current))
        {
            SoftwareMonitor.OnClose = @"SWD\Test\Monitor";
            await c.Start(); await c.Send(1);
            await WithTimeout(WaitForMonitor(), "pending callback");
            c.Client.Dispose();
            await WithTimeout(c.Serving, "callback during close");
            Check(DeviceRemoval.Recorded.Count == 1 && DeviceRemoval.Recorded[0] == SoftwareMonitor.OnClose, "late receipt");
        }
        Reset();
        using (var c = new Connection(current))
        {
            DriverProbe.State = DriverState.Starting;
            await c.Start(); await c.Send(1);
            SoftwareMonitor.Next.SetResult("SWD\\Test\\Monitor");
            await WithTimeout(WaitForProbe(), "driver start");
            DriverProbe.State = DriverState.Ready;
            var prefix = await c.Receive(1);
            var id = Encoding.ASCII.GetString(await c.Receive(prefix[0]));
            Check(id == "SWD\\Test\\Monitor", "valid ID reply");
            Check(DriverProbe.Inspected >= 2, "waited for the started driver");
            Check(DeviceRemoval.Recorded.Count == 1 && DeviceRemoval.Recorded[0] == id, "recorded ownership");
            Check(SoftwareMonitor.Created == 1 && SoftwareMonitor.Disposed == 0, "monitor alive during lease");
            await c.Send(0); Check((await c.Receive(1))[0] == 0, "release acknowledgment");
            await WithTimeout(c.Serving, "release");
            Check(SoftwareMonitor.Disposed == 1, "monitor disposed on release");
        }
        Reset();
        using (var c = new Connection(new SecurityIdentifier(WellKnownSidType.BuiltinGuestsSid, null)))
        {
            await c.Start(); await c.Send(1); var reply = await c.Receive(2);
            Check(reply[0] == 0 && reply[1] == 2, "wrong account denied");
            await WithTimeout(c.Serving, "deny"); Check(SoftwareMonitor.Created == 0, "no monitor for denied client");
        }
        Reset();
        using (var c = new Connection(current))
        {
            await c.Start(); await c.Send(9); var reply = await c.Receive(2);
            Check(reply[0] == 0 && reply[1] == 1, "bad request denied");
            await WithTimeout(c.Serving, "invalid request"); Check(SoftwareMonitor.Created == 0, "no monitor for bad request");
        }
        Reset();
        using (var c = new Connection(current))
        {
            await c.Start(); await c.Send(1); SoftwareMonitor.Next.SetResult("SWD\\Test\\Monitor");
            var prefix = await c.Receive(1); await c.Receive(prefix[0]);
            c.Client.Dispose(); await WithTimeout(c.Serving, "disconnect");
            Check(SoftwareMonitor.Disposed == 1, "monitor disposed after disconnect");
        }
        Reset();
        using (var c = new Connection(current))
        {
            await c.Start(); await c.Send(1); SoftwareMonitor.Next.SetResult("bad\nID");
            var reply = await c.Receive(2); Check(reply[0] == 0 && reply[1] == 3, "invalid ID rejected");
            await WithTimeout(c.Serving, "invalid ID"); Check(SoftwareMonitor.Disposed == 1 && DeviceRemoval.Recorded.Count == 0, "invalid ID cleanup");
        }
        Reset();
        using (var c = new Connection(current))
        {
            await c.Start(); await c.Send(1);
            await WithTimeout(WaitForMonitor(), "monitor creation");
            c.Client.Dispose(); await WithTimeout(c.Serving, "disconnect before ready");
            Check(SoftwareMonitor.Disposed == 1 && DeviceRemoval.Recorded.Count == 0, "pending monitor cleanup");
        }
        Reset();
        using (var c = new Connection(current))
        {
            DeviceRemoval.Result = false;
            await c.Start(); await c.Send(1); SoftwareMonitor.Next.SetResult("SWD\\Test\\Monitor");
            var reply = await c.Receive(2); Check(reply[0] == 0 && reply[1] == 9, "unexpected identifier on ownership recording");
            Check(DeviceRemoval.Recorded.Count == 1 && DriverProbe.Inspected == 0, "unowned device never used");
            await WithTimeout(c.Serving, "record failure"); Check(SoftwareMonitor.Disposed == 1, "record failure cleanup");
        }
        Reset();
        using (var c = new Connection(current))
        {
            await c.Start(); await c.Send(1); SoftwareMonitor.Next.SetResult("SWD\\Test\\Monitor");
            var prefix = await c.Receive(1); await c.Receive(prefix[0]);
            await c.Send(7); await WithTimeout(c.Serving, "invalid release");
            Check(SoftwareMonitor.Disposed == 1, "invalid release cleanup");
        }
        Console.WriteLine("PASS driver policy, receipt recovery, local pipe authorization, release and disconnect cleanup");
    }
    private static void CheckSetupReceipt()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        string marker = Path.Combine(folder, SetupReceipt.Owner), extra = Path.Combine(folder, "Monitor.id");
        bool Recoverable(string owner) => SetupReceipt.HasOnlySetupFiles(folder, owner, new[] { "setup.exe" });
        try
        {
            Check(SetupReceipt.Access().AreAccessRulesProtected, "setup directory must not inherit access");
            Check(!Recoverable("fixture"), "an unmarked folder is never recoverable");
            File.WriteAllText(marker, "fixture");
            Check(Recoverable("fixture") && !Recoverable("other"), "only the matching user can recover incomplete setup");
            File.WriteAllText(extra, "monitor");
            Check(!Recoverable("fixture"), "an owned device prevents installation recovery");
        }
        finally { File.Delete(marker); File.Delete(extra); Directory.Delete(folder); }
    }

    private static void CheckReceipt()
    {
        string temp = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        var receipt = new DeviceReceipt(temp);
        const string instance = @"SWD\SillDisplay\Monitor";
        try
        {
            Check(!receipt.Prepare(_ => false) && receipt.TryRead(out var empty) && empty == null, "preexisting device unclaimed");
            Check(receipt.Prepare(id => id == instance), "reserved exact unused instance");
            var recovered = new DeviceReceipt(temp);
            Check(recovered.TryRead(out var id) && id == instance, "interrupted enumeration recovery");
            Check(!recovered.Remember(@"SWD\Other\Monitor") && !recovered.Remember(instance + @"\other"), "foreign device rejected");
            Check(recovered.Remember(instance) && !recovered.Remember(instance + "2"), "receipt cannot change devices");
            recovered.Forget();
            var scratch = Path.Combine(temp, "Monitor.id.writing");
            File.WriteAllText(scratch, "SWD");
            Check(receipt.Prepare(_ => true), "interrupted reservation did not claim an instance");
            File.WriteAllText(scratch, instance + "-par");
            Check(receipt.TryRead(out id) && id == instance, "a torn device response cannot replace the reservation");
            Check(receipt.Remember(instance + "-1"), "record the final instance returned by Windows");
            File.WriteAllText(Path.Combine(temp, "Monitor.id.pending"), instance);
            Check(recovered.TryRead(out id) && id == instance + "-1", "committed identity survives interrupted reservation cleanup");
            recovered.Forget();
            File.WriteAllText(Path.Combine(temp, "Monitor.id.pending"), instance + "2");
            Check(!receipt.TryRead(out _), "pending receipt requires exact identity");
        }
        finally { receipt.Forget(); Directory.Delete(temp); }
    }
    private static async Task WaitForMonitor()
    {
        while (Volatile.Read(ref SoftwareMonitor.Created) == 0) await Task.Delay(10);
    }
    private static async Task WaitForProbe()
    {
        while (Volatile.Read(ref DriverProbe.Inspected) == 0) await Task.Delay(10);
    }
    private static int Main()
    {
        try { Run().GetAwaiter().GetResult(); return 0; }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }
}
