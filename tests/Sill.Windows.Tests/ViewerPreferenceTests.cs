using Sill.Windows.Viewer;

using static Sill.Windows.Tests.ProtocolTests;
using ViewPoint = Windows.Foundation.Point;

namespace Sill.Windows.Tests;

internal static class ViewerPreferenceTests
{
    internal static void Run()
    {
        ViewerKeyboardTests.Run();
        Check(ViewerGeometry.MapPointer(new(500, 250), 1000, 1000, 2000, 1000, ViewerPictureSize.Fit, 1, false) == new ViewPoint(.5, 0), "fit aligns clicks with the top edge");
        Check(ViewerGeometry.MapPointer(new(500, 100), 1000, 1000, 2000, 1000, ViewerPictureSize.Fit, 1, false) == null, "letterbox bars do not forward clicks");
        Check(ViewerGeometry.MapPointer(new(0, 500), 1000, 1000, 2000, 1000, ViewerPictureSize.Fill, 1, false) == new ViewPoint(.25, .5), "fill maps the cropped image");
        Check(ViewerGeometry.MapPointer(new(250, 250), 1000, 1000, 1000, 1000, ViewerPictureSize.ActualPixels, 2, false) == new ViewPoint(0, 0), "actual pixels takes display scaling into account");
        Check(ViewerGeometry.MapPointer(new(-1, 1100), 1000, 1000, 1000, 1000, ViewerPictureSize.Fit, 1, true) == new ViewPoint(0, 1), "drag release clamps to the picture boundary");
        Check(ViewerGeometry.MapPointer(new(1, 1), 0, 0, 1000, 1000, ViewerPictureSize.Fit, 1, false) == null, "unmeasured viewer ignores pointer input");

        var colors = new byte[4 * 32];
        for (int i = 0; i < 32; i++)
        {
            colors[i * 4] = 54; colors[i * 4 + 1] = 52; colors[i * 4 + 2] = 50;
        }
        Array.Fill(colors, (byte)245, 4 * 8, 4 * 4);
        Check(ViewerCaptionColor.FromTopRow(colors) is { R: 50, G: 52, B: 54, A: 255 }, "remote title color ignores small bright icons");
        Check(ViewerCaptionColor.FromTopRow([]) == null, "incomplete samples use the system caption color");

        Check(ViewerConnectionForm.ForEndpoint(false, false) is { CanConnect: false, CanForget: false, NeedsCode: false },
            "an incomplete endpoint hides the pairing field and disables actions");
        Check(ViewerConnectionForm.ForEndpoint(true, true) is { CanConnect: true, CanForget: true, NeedsCode: false, Action: "Connect" },
            "saved host reconnects without a code");
        Check(ViewerConnectionForm.ForEndpoint(true, false) is { CanConnect: true, CanForget: false, NeedsCode: true, Action: "Connect" } form &&
            form.Hint.Contains("leave the code empty", StringComparison.Ordinal), "new host allows a local connection with an optional pairing code");

        var hosts = ViewerHost.Merge([new("fd00::1", 7455, null), new("desktop.local", 7455, "Studio PC")],
            [new("Mac", "192.0.2.5", 7455, "mac-instance"), new("Mac", "fd00::1", 7455, "mac-instance"),
             new("Self", "192.0.2.6", 7455, "local-instance"), new("Nearby", "192.0.2.7", 7455, "another")],
            "local-instance");
        Check(hosts is [{ Name: "Mac", IsSaved: true }, { Name: "Studio PC", IsSaved: true }, { Name: "Nearby", IsSaved: false }],
            "home keeps saved labels, collapses alternate addresses and hides this computer");
        Check(ViewerHost.Merge([], [new("Same label", "192.0.2.10", 7455, "first"),
            new("Same label", "192.0.2.11", 7455, "second")]).Length == 2,
            "two computers with the same displayed name remain separate");

        var hostSettings = new RemoteHostSettings(new(60, 8_000_000, 1, false, false), false, true, false,
            SupportedBitrates: [8_000_000, 25_000_000], SupportedCaptureScales: [1, 2]);
        Check(new ViewerMediaPreferences().StreamRequest(hostSettings) is null,
            "following host quality preserves its current stream settings");
        var streamPreferences = new ViewerMediaPreferences(TargetBitrate: 25_000_000, CaptureScale: 2);
        Check(streamPreferences.StreamRequest(hostSettings) is { Bitrate: 25_000_000, CaptureScale: 2, MaxFPS: null, VideoCodec: null },
            "live quality requests contain only requested transport fields");
        Check(streamPreferences.StreamRequest(hostSettings with { SupportedBitrates = [8_000_000], SupportedCaptureScales = [1] }) is null,
            "a host's advertised quality choices restrict saved requests");
        Check(streamPreferences.StreamRequest(hostSettings with { Settings = hostSettings.Settings with { Bitrate = 25_000_000, CaptureScale = 2 } }) is null,
            "an already applied quality preference leaves the shared stream unchanged");
        Check(new ViewerMediaPreferences(TargetBitrate: -1, CaptureScale: double.NaN).Validated() is { TargetBitrate: 0, CaptureScale: 0 },
            "invalid saved quality requests revert to following the host");

        var folder = Directory.CreateTempSubdirectory("sill-view-preferences-");
        try
        {
            string path = Path.Combine(folder.FullName, "preferences.dpapi");
            Check(ViewerPreferences.Load(path) == new ViewerPreferences(),
                "viewer defaults to window thumbnails");
            foreach (bool command in new[] { true, false })
            {
                new ViewerPreferences(CtrlSendsCommand: command, CtrlBackspaceDeletesWord: !command).Save(path);
                var loaded = ViewerPreferences.Load(path);
                Check(loaded.CtrlSendsCommand == command && loaded.CtrlBackspaceDeletesWord != command,
                    "keyboard mappings save independently");
            }
            var expected = new ViewerPreferences(2, 1, 3, true, false, false, 2, true, 5, true);
            expected.Save(path);
            Check(ViewerPreferences.Load(path) == expected,
                "display, input, seamless appearance, scaling, and switcher preferences survive restart");
            Sill.Windows.Networking.SecretFile.Write(path,
                """{"pictureSize":2,"frameRate":1,"textSize":3,"reverseScroll":true,"controlHost":false}"""u8.ToArray());
            Check(ViewerPreferences.Load(path) == expected with { RequestHdr = true, SeamlessHeader = 0,
                    ShowStreamingIcon = false, ScalingFilter = 0, UseAppIconsInWindowSwitcher = false },
                "older preferences keep defaults for missing HDR, seamless, scaling, and switcher settings");
            var recordingPreferences = new ViewerPreferences(IncludeRecordingSound: false, RecordingFolder: folder.FullName);
            recordingPreferences.Save(path);
            Check(ViewerPreferences.Load(path) == recordingPreferences, "recording folder and sound survive restart");
            Check(new ViewerPreferences(RecordingFolder: "relative").Validate().RecordingFolder is null,
                "relative recording destinations revert to the default");
            var thumbnailMode = new ViewerPreferences(UseAppIconsInWindowSwitcher: false);
            thumbnailMode.Save(path);
            Check(ViewerPreferences.Load(path) == thumbnailMode,
                "explicit thumbnail mode survives preference save and reload");
            var qualityPreferences = thumbnailMode with { Media = streamPreferences with { Codec = "hevc", HardwareDecoding = false, Renderer = 2 } };
            qualityPreferences.Save(path);
            Check(ViewerPreferences.Load(path) == qualityPreferences,
                "viewer stream requests and local playback preferences survive together");
            new ViewerPreferences(99, -1, 57, true, false, false, 9, true, 7, false).Save(path);
            Check(ViewerPreferences.Load(path) == new ViewerPreferences(ReverseScroll: true, ControlHost: false,
                RequestHdr: false, ShowStreamingIcon: true, UseAppIconsInWindowSwitcher: false),
                "invalid numeric choices revert individually while thumbnail mode remains selected");
        }
        finally { folder.Delete(true); }
    }
}
