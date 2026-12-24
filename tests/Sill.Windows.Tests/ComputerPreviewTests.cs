using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Viewer;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class ComputerPreviewTests
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(5);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    internal static void Run()
    {
        var folder = Directory.CreateTempSubdirectory("sill-previews-");
        var path = Path.Combine(folder.FullName, "computer-previews.dpapi");
        var clock = new Clock();
        var paired = Enumerable.Range(0, 9).Select(i => $"test-device-{i}").ToArray();
        ComputerPreviews Load() => new(folder.FullName, paired, clock);
        try
        {
            var previews = Load();
            var first = new ComputerPreview(paired[0], clock.Now, 2, 1, [25, 26, 27, 255, 45, 46, 47, 255]);
            var available = new RemoteCatalog("Test computer", [], false, 1, default);
            foreach (var unavailable in new[] { available with { Locked = true }, available with { OffConsole = true } })
            {
                previews.Remember(first);
                ComputerPreview? current = first;
                var revocation = new ComputerPreviewRevocation();
                // The render queue can retain only the last catalog. An immediate
                // unlock or a source change must not erase the revocation.
                RemoteCatalog queued = unavailable;
                revocation.Observe(queued);
                queued = available;
                revocation.Observe(queued);
                Check(revocation.Pending, "a coalesced unavailable catalog still blocks previews");
                revocation.Apply(previews, paired[0], ref current);
                Check(!revocation.Pending && current is null && Load().Find(paired[0]) is null,
                    "a coalesced lock or inactive account removes saved and current previews before disconnect");
                current = first;
                revocation.Apply(previews, paired[0], ref current);
                Check(current == first, "a new frame after revocation is retained");
            }
            previews.Remember(first with { Height = int.MaxValue });
            previews.Remember(first with { Captured = clock.Now.AddSeconds(1) });
            previews.Remember(first with { Bgra = [] });
            Check(!File.Exists(path), "invalid frames are discarded");
            previews.Remember(first);
            Check(Load().Find(paired[0])?.Bgra.SequenceEqual(first.Bgra) == true &&
                Load().Find(paired[1]) is null && Wire.Decode<ComputerPreview[]>(File.ReadAllBytes(path)) is null,
                "preview data is protected and requires the correct host identity");
            clock.Now = clock.Now.AddHours(24);
            previews.Expire();
            Check(previews.Find(paired[0]) is null && !File.Exists(path), "24-hour preview expiry removes the file");
            foreach (var key in paired) previews.Remember(first with { Device = key, Captured = clock.Now });
            Check(Load().Find(paired[0]) is null && Load().Find(paired[1]) is not null, "only eight recent previews are stored");
            var last = new ComputerPreviews(folder.FullName, [paired[^1]], clock);
            Check(Load().Find(paired[1]) is null, "unpaired previews are dropped on startup");
            last.Remove(paired[^1]);
            Check(!File.Exists(path), "forget removes the last preview");
            SecretFile.Write(path, "[null,{}]"u8.ToArray());
            Check(Load().Find(paired[0]) is null && !File.Exists(path), "invalid entries in protected data are pruned");
            File.WriteAllBytes(path, [1, 2, 3]);
            Check(Load().Find(paired[0]) is null && !File.Exists(path), "corrupt storage falls back to icons");
            using (var large = File.Create(path)) large.SetLength(2 * 1024 * 1024 + 1);
            Check(Load().Find(paired[0]) is null && !File.Exists(path), "oversized storage is discarded before decryption");
            Console.WriteLine("PASS paired computer preview storage, privacy, limits and expiration.");
        }
        finally { File.Delete(path); folder.Delete(); }
    }
}
