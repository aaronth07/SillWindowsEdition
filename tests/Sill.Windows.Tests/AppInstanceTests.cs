using System.IO.Pipes;
using Sill.Windows;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class AppInstanceTests
{
    internal static async Task RunAsync()
    {
        Check(HostOptions.Parse([]).LaunchKind == AppLaunchKind.Normal, "default launch retains the normal intent");
        Check(HostOptions.Parse(["--viewer"]).LaunchKind == AppLaunchKind.Viewer, "viewer flag selects the viewer intent");
        Check(HostOptions.Parse(["--pair-device"]).LaunchKind == AppLaunchKind.PairDevice, "pairing flag selects device pairing");
        Check(HostOptions.Parse(["--host-settings"]).LaunchKind == AppLaunchKind.HostSettings, "settings flag selects host settings");
        Check(HostOptions.Parse(["--startup"]).LaunchKind == AppLaunchKind.Startup, "sign-in flag selects background startup");
        foreach (string[] conflicting in new[] { new[] { "--viewer", "--pair-device" }, new[] { "--pair-device", "--host-settings" }, new[] { "--host-settings", "--synthetic" } })
        {
            bool rejected = false;
            try { HostOptions.Parse(conflicting); }
            catch (ArgumentException) { rejected = true; }
            Check(rejected, "conflicting launch intents are rejected");
        }
        string conflict = AppInstance.DescribeVersionConflict(new Version(0, 7, 6));
        Check(conflict.Contains("Sill 0.7.6 is still running") && conflict.Contains("You opened Sill ") && conflict.Contains("Quit Sill"),
            "version conflict identifies the active version and explains switching builds");
        Check(AppInstance.DescribeVersionConflict(null).StartsWith("Another version of Sill is still running", StringComparison.Ordinal),
            "unavailable executable metadata keeps actionable conflict text");
        Check(!AppLifetimePolicy.ShouldExit(0, true, false), "closing the viewer keeps tray hosting alive");
        Check(AppLifetimePolicy.ShouldExit(0, true, true), "explicit Quit ends tray hosting");
        Check(AppLifetimePolicy.ShouldExit(0, false, false), "viewer-only mode exits when its last window closes");
        Check(!AppLifetimePolicy.ShouldExit(1, true, true), "Quit lets open viewers finish closing");
        Check(AppLifetimePolicy.IsSharingConflict(new IOException("fixture", unchecked((int)0x80070020))),
            "an older host settings lease is a nonfatal sharing conflict");
        Check(AppLifetimePolicy.IsSharingConflict(new ArgumentException("fixture",
            new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.AddressAlreadyInUse))),
            "a listen-port collision is a nonfatal sharing conflict");
        Check(!AppLifetimePolicy.IsSharingConflict(new UnauthorizedAccessException()),
            "permission failures retain their error path");
        var router = new AppActivationRouter();
        var startupRequests = new List<AppLaunchKind>();
        Check(router.Dispatch(AppLaunchKind.Viewer) && router.Dispatch(AppLaunchKind.Normal) && router.Dispatch(AppLaunchKind.Viewer),
            "launches during media setup are acknowledged");
        router.Attach(kind => { startupRequests.Add(kind); return true; });
        Check(startupRequests.SequenceEqual(new[] { AppLaunchKind.Normal }), "normal launch survives startup request coalescing");
        Check(router.Dispatch(AppLaunchKind.Viewer) && startupRequests.Count == 2,
            "launches after startup dispatch immediately");
        var actionRouter = new AppActivationRouter();
        var actions = new List<AppLaunchKind>();
        actionRouter.Dispatch(AppLaunchKind.Normal);
        actionRouter.Dispatch(AppLaunchKind.PairDevice);
        actionRouter.Dispatch(AppLaunchKind.PairDevice);
        actionRouter.Dispatch(AppLaunchKind.HostSettings);
        actionRouter.Dispatch(AppLaunchKind.Startup);
        actionRouter.Attach(kind => { actions.Add(kind); return true; });
        Check(actions.SequenceEqual(new[] { AppLaunchKind.Normal, AppLaunchKind.PairDevice, AppLaunchKind.HostSettings }),
            "explicit startup actions survive normal-launch coalescing and duplicate requests");
        var directory = Directory.CreateTempSubdirectory("sill-instance-test-");
        try
        {
            string state = directory.FullName;
            string same = Path.Combine(state, ".") + Path.DirectorySeparatorChar;
            Check(AppInstance.PipeName(state) == AppInstance.PipeName(same.ToUpperInvariant()),
                "activation directory spelling is canonical");
            Check(!AppInstance.PipeName(state).Contains(state, StringComparison.OrdinalIgnoreCase),
                "activation name contains only a digest");
            using (var first = AppInstance.TryAcquire(state) ?? throw new InvalidOperationException("Expected primary instance."))
            {
                using var duplicate = AppInstance.TryAcquire(state);
                Check(duplicate is null, "second instance cannot own the same settings");
                using var other = AppInstance.TryAcquire(Path.Combine(state, "other"));
                Check(other is not null, "isolated settings can run independently");
                var received = new List<AppLaunchKind>();
                first.Start(kind => { lock (received) received.Add(kind); return true; });
                Check(await AppInstance.ActivateAsync(state, AppLaunchKind.Normal), "normal launch activates existing instance");
                Check(await AppInstance.ActivateAsync(state, AppLaunchKind.Viewer), "viewer launch activates existing instance");
                Check(await AppInstance.ActivateAsync(state, AppLaunchKind.PairDevice), "pairing launch activates existing instance");
                Check(await AppInstance.ActivateAsync(state, AppLaunchKind.HostSettings), "settings launch activates existing instance");
                Check(!await AppInstance.ActivateAsync(state, (AppLaunchKind)255), "unknown activation commands are refused");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using (var malformed = new NamedPipeClientStream(".", AppInstance.PipeName(state), PipeDirection.InOut,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
                {
                    await malformed.ConnectAsync(timeout.Token);
                    await malformed.WriteAsync(new byte[] { 99, 1 }, timeout.Token);
                    byte[] answer = new byte[1];
                    await malformed.ReadExactlyAsync(answer, timeout.Token);
                    Check(answer[0] == 0, "unknown activation protocol is refused");
                }
                Check(await AppInstance.ActivateAsync(state, AppLaunchKind.Normal), "activation continues after refused messages");
                lock (received)
                    Check(received.SequenceEqual(new[] { AppLaunchKind.Normal, AppLaunchKind.Viewer, AppLaunchKind.PairDevice, AppLaunchKind.HostSettings, AppLaunchKind.Normal }),
                        "each accepted request is delivered once");
                using (var mismatch = new NamedPipeClientStream(".", AppInstance.PipeName(state), PipeDirection.InOut,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
                {
                    await mismatch.ConnectAsync(timeout.Token);
                    await mismatch.WriteAsync(new byte[] { 2, (byte)AppLaunchKind.PairDevice }, timeout.Token);
                    byte[] answer = new byte[1];
                    await mismatch.ReadExactlyAsync(answer, timeout.Token);
                    Check(answer[0] == 0x32, "versioned activation requests negotiate before dispatch");
                    await mismatch.WriteAsync(new byte[] { 0, 0, 0, 0 }, timeout.Token);
                    await mismatch.ReadExactlyAsync(answer, timeout.Token);
                    Check(answer[0] == 0x56, "different builds refuse activation");
                }
                lock (received) Check(received.Count == 5, "different builds leave the running instance unchanged");
            }
            string legacyState = Path.Combine(state, "legacy");
            using (var legacy = new NamedPipeServerStream(AppInstance.PipeName(legacyState), PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var oldServer = Task.Run(async () =>
                {
                    await legacy.WaitForConnectionAsync(deadline.Token);
                    byte[] request = new byte[2];
                    await legacy.ReadExactlyAsync(request, deadline.Token);
                    // The 0.4.1/0.5.0 server accepted only protocol 1.
                    await legacy.WriteAsync(new byte[] { request[0] == 1 ? (byte)0x53 : (byte)0 }, deadline.Token);
                });
                var result = await AppInstance.RequestActivationAsync(legacyState, AppLaunchKind.Normal, deadline.Token);
                await oldServer;
                Check(result == AppActivationResult.DifferentVersion, $"an upgrade must never activate an older build (result: {result})");
            }
            using var replacement = AppInstance.TryAcquire(state);
            Check(replacement is not null, "orderly shutdown releases the instance lease");
        }
        finally { directory.Delete(true); }
    }
}
