using Sill.Windows.Host;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class OwnedDisplayModeTests
{
    internal static async Task RunAsync()
    {
        DisplayBindingTests.Run();
        var target = new VirtualDisplayMode(1600, 900);
        var old = new VirtualDisplayMode(1280, 720);
        byte[] oldBytes = VirtualDisplayDriver.ModeRequest(old);
        byte[] targetBytes = VirtualDisplayDriver.ModeRequest(target);
        int changes = 0, reads = 0, pings = 0;
        bool applied = false;
        byte[]? Read(string name, int index) => index switch
        {
            -1 => applied && ++reads > 1 ? targetBytes : oldBytes,
            0 => oldBytes,
            1 => targetBytes,
            _ => null
        };
        int Change(string name, byte[] value, uint flags)
        {
            changes++;
            if (flags == 0) applied = true;
            return 0;
        }
        bool result = await VirtualDisplayDriver.ChangeOwnedModeAsync(target, () => "owned", Read, Change,
            () => pings++, default, 3, 0);
        Check(result && changes == 2 && pings == 1, "owned mode is tested, applied once, and confirmed");

        changes = 0;
        result = await VirtualDisplayDriver.ChangeOwnedModeAsync(target, () => "owned",
            (_, i) => i is -1 or 0 ? oldBytes : null, Change, () => { }, default, 1, 0);
        Check(!result && changes == 0, "unadvertised owned mode is not changed");

        changes = 0;
        result = await VirtualDisplayDriver.ChangeOwnedModeAsync(target, () => "owned",
            (_, i) => i == -1 ? oldBytes : targetBytes, (_, _, _) => { changes++; return -2; },
            () => { }, default, 1, 0);
        Check(!result && changes == 1, "unsupported test result does not apply the mode");

        changes = 0;
        await ExpectError<IOException>(() => VirtualDisplayDriver.ChangeOwnedModeAsync(target, () => "owned",
            (_, i) => i == -1 ? oldBytes : targetBytes, (_, _, _) => { changes++; return 0; },
            () => { }, default, 2, 0));
        Check(changes == 2, "unconfirmed mode is not applied repeatedly");

        int resolutions = 0;
        changes = 0;
        await ExpectError<IOException>(() => VirtualDisplayDriver.ChangeOwnedModeAsync(target,
            () => ++resolutions < 4 ? "owned" : "different", (_, i) => i == -1 ? oldBytes : targetBytes,
            (_, _, _) => { changes++; return 0; }, () => { }, default, 1, 0));
        Check(changes == 0, "changed source prevents a mode operation");

        int activationResolves = 0, activationLists = 0, activationPolls = 0, activationChanges = 0;
        bool activationApplied = false;
        string source = await VirtualDisplayDriver.ActivateOwnedModeAsync(target,
            () => ++activationResolves <= 2 ? null : "owned",
            (_, index) =>
            {
                if (index == -1)
                {
                    if (!activationApplied && activationLists == 0) { activationLists++; return null; }
                    return activationApplied && ++activationPolls > 2 ? targetBytes : oldBytes;
                }
                if (index == 0) { activationLists++; return activationLists < 3 ? oldBytes : targetBytes; }
                return null;
            },
            (_, _, flags) => { activationChanges++; if (flags == 0) activationApplied = true; return 0; },
            () => { }, default, 8, 0);
        Check(source == "owned" && activationChanges == 2 && activationPolls == 3,
            "delayed display activation and mode availability apply only once and wait for exact readback");

        changes = 0;
        await ExpectError<IOException>(() => VirtualDisplayDriver.ActivateOwnedModeAsync(target, () => null,
            (_, _) => throw new Exception("unavailable source was read"),
            (_, _, _) => { changes++; return 0; }, () => { }, default, 2, 0));
        Check(changes == 0, "unavailable or cloned display source is never changed");

        var fractional = VirtualDisplayDriver.ModeRequest(target);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(fractional.AsSpan(184), 59);
        Check(VirtualDisplayDriver.ModeMatches(fractional, target), "Windows can report a nominal 60 Hz mode as 59 Hz");
        string retained = await VirtualDisplayDriver.ActivateOwnedModeAsync(target, () => "owned",
            (_, i) => i is -1 or 0 ? oldBytes : null, (_, _, _) => throw new Exception("unexpected mode change"),
            () => { }, default, 3, 0);
        Check(retained == "owned", "a usable independent output survives a missing preferred mode");
        int delays = 0;
        await VirtualDisplayDriver.ActivateOwnedModeAsync(target, () => "owned",
            (_, i) => i is -1 or 0 ? oldBytes : null, (_, _, _) => throw new Exception("unexpected mode change"),
            () => delays++, default, 60, 0);
        Check(delays is >= 1 and <= 5, "a usable monitor does not wait six seconds for an unsupported mode");

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await ExpectError<OperationCanceledException>(() => VirtualDisplayDriver.ChangeOwnedModeAsync(target,
            () => throw new Exception("cancelled operation resolved a source"), (_, _) => null,
            (_, _, _) => 0, () => { }, cancelled.Token, 1, 0));
        Check(!VirtualDisplayDriver.ModeMatches(new byte[10], target), "short mode data is rejected");
    }

    private static async Task ExpectError<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
