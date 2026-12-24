using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Sill.Windows.Host;
using Sill.Windows.Protocol;
using static Sill.Windows.Tests.ProtocolTests;

namespace Sill.Windows.Tests;

internal static class HostSettingsTests
{
    internal static async Task RunAsync()
    {
        Persistence();
        await SynchronizationAsync();
        await RecordingNoticeTests.RunAsync();
        await FileReceiverTests.RunAsync();
        await FileHostTests.RunAsync();
    }

    internal static void PointerPersistence()
    {
        var directory = Directory.CreateTempSubdirectory("sill-pointer-settings-");
        try
        {
            var store = new HostPreferencesStore(directory.FullName);
            Sill.Windows.Networking.SecretFile.Write(Path.Combine(directory.FullName, "sharing.dpapi"), Wire.Encode(new { settings = HostPreferences.Default.Settings }));
            Check(store.Load().PointerSpeed == 10 && !store.Load().TouchInput, "legacy pointer defaults");
            var value = HostPreferences.Default with { PointerSpeed = 20, TouchInput = true };
            store.Save(value);
            Check(new HostPreferencesStore(directory.FullName).Load() == value, "protected pointer settings survive reopening");
            Check(!System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(directory.FullName, "sharing.dpapi"))).Contains("pointerSpeed", StringComparison.Ordinal), "pointer settings protected at rest");
            foreach (int speed in new[] { int.MinValue, 1, 31, int.MaxValue })
                Check((value with { PointerSpeed = speed }).Validated().PointerSpeed == 10, "invalid pointer speed defaults");
            foreach (int speed in new[] { 2, 10, 30 })
                Check((value with { PointerSpeed = speed }).Validated().PointerSpeed == speed, "valid pointer speed retained");
        }
        finally { directory.Delete(true); }
    }

    private static void Persistence()
    {
        var directory = Directory.CreateTempSubdirectory("sill-settings-test-");
        try
        {
            var store = new HostPreferencesStore(directory.FullName);
            Check(store.Load() == HostPreferences.Default && store.Persistent, "missing settings use defaults");
            var expected = new HostPreferences(new(60, 25_000_000, 2, false), true);
            Sill.Windows.Networking.SecretFile.Write(Path.Combine(directory.FullName, "sharing.dpapi"),
                Wire.Encode(new { settings = expected.Settings, shareClipboard = true }));
            Check(store.Load() is { ShareClipboard: true, ClipboardImages: false },
                "a host upgrading from text-only sharing must opt in before sharing images");
            Sill.Windows.Networking.SecretFile.Write(Path.Combine(directory.FullName, "sharing.dpapi"),
                Wire.Encode(new { settings = expected.Settings, shareClipboard = true, keepDisplayConnected = true, highResolutionDisplay = true }));
            var upgraded = store.Load();
            Check(upgraded == (expected with { HighResolutionDisplay = true }) && store.Persistent,
                "Older preferences retain quality but cannot keep an idle display attached");
            using (var json = JsonDocument.Parse(Wire.Encode(upgraded)))
                Check(!json.RootElement.TryGetProperty("keepDisplayConnected", out _), "obsolete display retention is no longer saved");
            store.Save(expected);
            Check(store.Persistent && store.Error is null, "preferences save succeeds");
            Check(new HostPreferencesStore(directory.FullName).Load() == expected, "preferences survive reopening");
            store.Save(expected with { SeparateDisplays = true });
            Check(new HostPreferencesStore(directory.FullName).Load().SeparateDisplays,
                "an explicit gap requirement survives reopening");
            store.Save(expected);
            var audioPreferences = expected with { AudioEndpoint = "test.output", Settings = expected.Settings with { AudioCodec = AudioCodec.Pcm16, AudioChannels = 1 } };
            store.Save(audioPreferences);
            Check(new HostPreferencesStore(directory.FullName).Load() == audioPreferences,
                "local capture endpoint and negotiated audio preferences survive protected persistence");
            var bytes = File.ReadAllBytes(Path.Combine(directory.FullName, "sharing.dpapi"));
            Check(!System.Text.Encoding.UTF8.GetString(bytes).Contains("shareClipboard", StringComparison.Ordinal), "preferences protected at rest");
            File.WriteAllText(Path.Combine(directory.FullName, "sharing.dpapi"), "invalid settings");
            store = new(directory.FullName);
            Check(store.Load() == HostPreferences.Default && !store.Persistent && store.Error is not null,
                "corrupt preferences fall back with a visible storage error");
            store.Save(expected);
            Check(store.Persistent && store.Error is null && new HostPreferencesStore(directory.FullName).Load() == expected,
                "saving repairs corrupt preferences");
            var invalid = new HostPreferences(new(-1, -1, double.NaN, false, true)).Validated();
            Check(invalid.Settings == new StreamSettings(PrioritizeSpeed: false, VirtualDisplay: true), "stored settings use the protocol whitelist");
            string blocked = Path.Combine(directory.FullName, "blocked");
            File.WriteAllText(blocked, "fixture");
            store = new(blocked);
            store.Save(expected);
            Check(!store.Persistent && store.Error is not null, "storage failure keeps session usable and reports persistence loss");
            var temporary = new HostPreferencesStore(null);
            temporary.Save(expected);
            Check(!temporary.Persistent && temporary.Error is null && temporary.Load() == HostPreferences.Default,
                "temporary mode leaves no saved settings");
            Check(!Directory.EnumerateFiles(directory.FullName, "*.tmp").Any(), "atomic write temporary files are removed");
        }
        finally { directory.Delete(true); }
    }

    private static async Task SynchronizationAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var host = new StreamHost("Test host", "unused", true, () => []);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var first = new TcpClient();
        await first.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, deadline.Token);
        using var firstServer = await listener.AcceptTcpClientAsync(deadline.Token);
        using var second = new TcpClient();
        await second.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, deadline.Token);
        using var secondServer = await listener.AcceptTcpClientAsync(deadline.Token);
        using var sessions = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var sessionOne = host.RunSessionAsync(firstServer.GetStream(), sessions.Token);
        var sessionTwo = host.RunSessionAsync(secondServer.GetStream(), sessions.Token);
        try
        {
            await Wire.WriteAsync(first.GetStream(), MessageKind.Hello, Wire.Encode(new { protocol = 1 }), deadline.Token);
            await Wire.WriteAsync(second.GetStream(), MessageKind.Hello, Wire.Encode(new { protocol = 1 }), deadline.Token);
            var initial = await ReadSettings(first.GetStream(), deadline.Token);
            var virtualState = initial.GetProperty("virtualDesktopState");
            Check(virtualState.GetProperty("available").ValueKind == JsonValueKind.False &&
                virtualState.GetProperty("shown").ValueKind == JsonValueKind.False &&
                virtualState.GetProperty("hz").GetInt32() == 60 && initial.GetProperty("settings").GetProperty("virtualDesktop").ValueKind == JsonValueKind.False,
                "virtual desktop settings include the required Swift state fields and default to off");
            await ReadSettings(second.GetStream(), deadline.Token);
            Check(!initial.GetProperty("persistent").GetBoolean() &&
                !initial.GetProperty("virtualDisplayAvailable").GetBoolean(), "temporary host reports capabilities truthfully");
            var viewport = new Viewport(800, 600, 1, 60);
            await SendViewport(first.GetStream(), viewport);
            Check(host.LatestViewport == viewport, "the first connected peer's viewport reaches the sizing controller");
            var otherViewport = viewport with { Width = 1200, Scale = 2 };
            await SendViewport(second.GetStream(), otherViewport);
            Check(host.LatestViewport == otherViewport, "the second connected peer can resize an existing shared source");
            await SendViewport(first.GetStream(), viewport with { Width = 0 });
            Check(host.LatestViewport == otherViewport, "an invalid peer viewport leaves the shared sizing owner unchanged");
            host.SetSharingPaused(true);
            await SendViewport(first.GetStream(), viewport);
            Check(host.LatestViewport == otherViewport, "privacy pause prevents a peer from changing window sizing");
            host.SetSharingPaused(false);
            await SendViewport(first.GetStream(), viewport with { Scale = null });
            Check(host.LatestViewport == viewport with { Scale = null }, "text scale Off is delivered for its own connection");
            host.ChangeSettings(new(null, null, 25_000_000, 2, false));
            var localOne = await ReadSettings(first.GetStream(), deadline.Token);
            var localTwo = await ReadSettings(second.GetStream(), deadline.Token);
            Check(Bitrate(localOne) == 25_000_000 && Bitrate(localTwo) == 25_000_000, "local settings reach every connected device");
            await Wire.WriteAsync(first.GetStream(), MessageKind.ChangeSettings,
                Wire.Encode(new { token = 42, bitrate = 4_000_000, captureScale = 1, maxFPS = 120 }), deadline.Token);
            var answer = await ReadSettings(first.GetStream(), deadline.Token);
            var broadcast = await ReadSettings(second.GetStream(), deadline.Token);
            Check(answer.GetProperty("answering").GetInt64() == 42 && Bitrate(answer) == 4_000_000 &&
                Bitrate(broadcast) == 4_000_000, "remote settings acknowledge their token and synchronize other devices");
            Check(host.State.Settings == new StreamSettings(120, 4_000_000, 1, false),
                "host snapshot follows the paired client's frame rate and quality choices");
            host.ChangeSettings(new(null, -5, -5, 3, null));
            Check(host.State.Settings == new StreamSettings(120, 4_000_000, 1, false), "invalid local settings preserve valid values");

            async Task SendViewport(Stream stream, Viewport value)
            {
                await Wire.WriteAsync(stream, MessageKind.Viewport, Wire.Encode(value), deadline.Token);
                byte[] nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(8);
                await Wire.WriteAsync(stream, MessageKind.Ping, nonce, deadline.Token);
                while (await Wire.ReadAsync(stream, Wire.MaxClientPayload, deadline.Token) is { } message)
                    if (message.Kind == MessageKind.Pong && message.Payload.SequenceEqual(nonce)) return;
                throw new EndOfStreamException("Expected viewport processing acknowledgment.");
            }
        }
        finally
        {
            await sessions.CancelAsync();
            try { await Task.WhenAll(sessionOne, sessionTwo); }
            catch (OperationCanceledException) when (sessions.IsCancellationRequested) { }
        }
    }

    private static int Bitrate(JsonElement state) => state.GetProperty("settings").GetProperty("bitrate").GetInt32();

    private static async Task<JsonElement> ReadSettings(Stream stream, CancellationToken ct)
    {
        while (await Wire.ReadAsync(stream, Wire.MaxClientPayload, ct) is { } message)
            if (message.Kind == MessageKind.HostSettings) return Wire.Decode<JsonElement>(message.Payload);
        throw new EndOfStreamException("Expected host settings.");
    }
}
