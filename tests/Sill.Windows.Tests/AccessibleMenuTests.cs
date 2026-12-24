using System.Diagnostics;
using System.Windows.Forms;
using Sill.Windows.Desktop;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class AccessibleMenuTests
{
    internal static async Task RunAsync()
    {
        var ready = new TaskCompletionSource<Form>(TaskCreationOptions.RunContinuationsAsynchronously);
        int invoked = 0;
        var thread = new Thread(() =>
        {
            try
            {
                using var form = new Form { Text = "Accessible menu fixture", Width = 400, Height = 200 };
                var strip = new MenuStrip();
                var action = new ToolStripMenuItem("Run fixture action");
                action.Click += (_, _) => Interlocked.Increment(ref invoked);
                strip.Items.Add(action);
                strip.Items.Add(new ToolStripMenuItem("Disabled fixture action") { Enabled = false });
                form.MainMenuStrip = strip;
                form.Controls.Add(strip);
                form.Shown += (_, _) => { form.Activate(); ready.TrySetResult(form); };
                Application.Run(form);
            }
            catch (Exception error) { ready.TrySetException(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var fixture = await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await Task.Delay(200);
            using var process = Process.GetCurrentProcess();
            var request = new AccessibleMenuRequest((long)fixture.Handle, Environment.ProcessId,
                process.StartTime.ToUniversalTime().Ticks, "Accessible menu fixture");
            var snapshot = AccessibleMenuWorker.Query(request);
            Check(snapshot is { Items.Count: > 0 }, "UI Automation reads controlled menu fixture");
            var action = snapshot!.Items.Single(item => item.Title == "Run fixture action");
            Check(action.Id.Length <= 64 && action.Enabled && action.Children is null, "accessible command fits protocol and supports invocation");
            var disabled = snapshot.Items.Single(item => item.Title == "Disabled fixture action");
            Check(!disabled.Enabled, "disabled menu items remain disabled");
            var stale = AccessibleMenuWorker.Query(request with { ExpectedHash = "stale", Id = action.Id, Title = action.Title });
            Check(stale is null || stale.Result == DesktopMenuActionResult.Rejected, "stale accessible menu snapshot rejected");
            var changed = AccessibleMenuWorker.Query(request with { ExpectedHash = snapshot.Hash, Id = action.Id, Title = "Changed title" });
            Check(changed is null || changed.Result == DesktopMenuActionResult.Rejected, "changed menu title rejected");
            Check(AccessibleMenuWorker.Query(request with { ProcessStart = 1 }) is null, "process identity mismatch rejected");
            if (Native.GetAncestor(Native.GetForegroundWindow(), 2) == fixture.Handle)
            {
                int authorizationChecks = 0;
                var denied = AccessibleMenuWorker.Query(request with { ExpectedHash = snapshot.Hash, Id = action.Id, Title = action.Title }, () =>
                {
                    authorizationChecks++;
                    return false;
                });
                Check(denied?.Result == DesktopMenuActionResult.Rejected && authorizationChecks == 1 && Volatile.Read(ref invoked) == 0,
                    "revoked host authorization rejects a provider-ready command");
                Check(AccessibleMenuWorker.Query(request with { ExpectedHash = snapshot.Hash, Id = action.Id, Title = action.Title }, () =>
                {
                    authorizationChecks++;
                    return true;
                })?.Result == DesktopMenuActionResult.Invoked,
                    "accessible fixture command invoked");
                await Task.Delay(150);
                Check(Volatile.Read(ref invoked) == 1 && authorizationChecks == 2, "fixture command invoked exactly once after host authorization");
                Console.WriteLine("PASS provider-ready authorization denial and single authorized menu invocation");
            }
            else
            {
                Check(AccessibleMenuWorker.Query(request with { ExpectedHash = snapshot.Hash, Id = action.Id, Title = action.Title }) is null,
                    "background window invocation rejected");
                Check(Volatile.Read(ref invoked) == 0, "background window command untouched");
                Console.WriteLine("SKIP UI Automation invocation: the controlled fixture could not obtain foreground activation.");
            }
            Console.WriteLine("PASS isolated UI Automation menu enumeration and identity rejection");
        }
        finally
        {
            fixture.BeginInvoke(() => fixture.Close());
            Check(thread.Join(TimeSpan.FromSeconds(10)), "accessible menu fixture closes");
        }
    }
}
