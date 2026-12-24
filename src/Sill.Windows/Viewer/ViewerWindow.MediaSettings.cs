using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sill.Windows.Audio;
using Sill.Windows.Protocol;

namespace Sill.Windows.Viewer;

internal sealed record ViewerMediaPreferences(string Codec = "auto", int BitDepth = 8, bool Chroma444 = false,
    bool HardwareDecoding = true, int Renderer = 0, int VSync = 0, string? AudioEndpoint = null,
    string AudioCodec = "auto", int AudioChannels = 2, int TargetBitrate = 0, double CaptureScale = 0)
{
    internal ViewerMediaPreferences Validated() => this with
    {
        Codec = Codec is "hevc" or "av1" ? Codec : "auto", BitDepth = BitDepth == 10 ? 10 : 8,
        Renderer = Renderer is >= 0 and <= 2 ? Renderer : 0, VSync = VSync is >= 0 and <= 2 ? VSync : 0,
        AudioEndpoint = AudioEndpoints.ValidId(AudioEndpoint) ? AudioEndpoint : null,
        AudioCodec = AudioCodec is "aac-eld" or "pcm-s16le" ? AudioCodec : "auto",
        AudioChannels = AudioChannels is 1 or 2 or 6 or 8 ? AudioChannels : 2,
        TargetBitrate = TargetBitrate is 4_000_000 or 8_000_000 or 15_000_000 or 25_000_000 or 40_000_000 or 80_000_000 or 150_000_000 ? TargetBitrate : 0,
        CaptureScale = CaptureScale is 1 or 2 ? CaptureScale : 0
    };

    internal SettingsChange? StreamRequest(RemoteHostSettings host)
    {
        int? bitrate = TargetBitrate > 0 && TargetBitrate != host.Settings.Bitrate &&
            (host.SupportedBitrates is null || host.SupportedBitrates.Contains(TargetBitrate)) ? TargetBitrate : null;
        double? scale = CaptureScale > 0 && CaptureScale != host.Settings.CaptureScale &&
            (host.SupportedCaptureScales is null || host.SupportedCaptureScales.Contains(CaptureScale)) ? CaptureScale : null;
        return bitrate is null && scale is null ? null : new(null, null, bitrate, scale, null);
    }
}

internal sealed partial class ViewerWindow
{
    private ViewerMediaPreferences mediaPreferences = new();
    private event Action? mediaPreferencesChanged;
    private RemoteHostSettings? currentHostSettings;
    private bool streamRequestsSent;
    private Action? refreshStreamControls;
    private readonly TextBlock viewerStreamStatus = SettingsNote("");
    private static readonly int[] RequestedBitrates = [0, 4_000_000, 8_000_000, 15_000_000, 25_000_000, 40_000_000, 80_000_000, 150_000_000];

    private StackPanel BuildConnectionSettings()
    {
        var panel = new StackPanel { Spacing = 8 };
        var bitrate = StreamChoice("Quality", ["Follow host", "4 Mbps", "8 Mbps", "15 Mbps", "25 Mbps", "40 Mbps", "80 Mbps", "150 Mbps"]);
        var resolution = StreamChoice("Resolution", ["Follow host", "Standard (1×)", "High (2×)"]);
        var requests = new StackPanel { Spacing = 8 };
        requests.Children.Add(SettingsControls.Row("Quality", bitrate, "Target bitrate at 60 fps. Changes apply to all viewers."));
        requests.Children.Add(SettingsControls.Row("Resolution", resolution, "Request a capture scale for the shared stream."));
        requests.Children.Add(SettingsControls.Row("Frame rate", frameRate, "Automatic follows this display up to 120 fps, or 60 fps on remote connections and in energy saver."));
        requests.Children.Add(SettingsControls.Row("Request HDR", requestHdr, "Request HDR on the next connection."));
        requests.Children.Add(hdrStatus);
        panel.Children.Add(new Border { Child = requests, CornerRadius = new(8), BorderThickness = new(1),
            Padding = new(12), Style = (Style)Application.Current.Resources["HostSettingsCard"] });
        panel.Children.Add(viewerStreamStatus);
        var shared = BuildSharedStreamOptions(out var updateShared);
        panel.Children.Add(shared);
        var codec = StreamChoice("Preferred video codec", ["Automatic", "HEVC", "AV1 (experimental)"]);
        var depth = StreamChoice("Preferred bit depth", ["8-bit SDR", "10-bit when available"]);
        var chroma = new ToggleSwitch { Header = "Full color resolution (4:4:4)" };
        var audioCodec = StreamChoice("Preferred audio codec", ["Automatic", "AAC-ELD", "PCM 16-bit"]);
        var audioChannels = StreamChoice("Preferred audio channels", ["Mono (PCM)", "Stereo", "5.1 (PCM)", "7.1 (PCM)"]);
        var capabilityNote = SettingsNote("");
        void RefreshAvailability()
        {
            updateShared();
            bool mac = currentCatalog?.EffectiveMacFeatures is { IsWindowsHost: false };
            bitrate.IsEnabled = resolution.IsEnabled = !locked && !(currentHostSettings?.SessionPaired == false &&
                currentCatalog?.EffectiveMacFeatures is { IsWindowsHost: true });
            var capabilities = currentCatalog?.VideoCapabilities ?? currentHostSettings?.VideoCapabilities;
            ((ComboBoxItem)codec.Items[2]).IsEnabled = capabilities is { Version: 1 } ? capabilities.Supports("av1") : !mac;
            ((ComboBoxItem)depth.Items[1]).IsEnabled = capabilities is { Version: 1 } ? capabilities.SupportsDepth(10) : !mac;
            chroma.IsEnabled = capabilities is { Version: 1 } ? capabilities.Supports444 : !mac;
            ((ComboBoxItem)audioCodec.Items[2]).IsEnabled = !mac;
            foreach (int index in new[] { 0, 2, 3 }) ((ComboBoxItem)audioChannels.Items[index]).IsEnabled = !mac;
            for (int index = 1; index < RequestedBitrates.Length; index++)
                ((ComboBoxItem)bitrate.Items[index]).IsEnabled = currentHostSettings?.SupportedBitrates is not { } rates || rates.Contains(RequestedBitrates[index]);
            for (int index = 1; index <= 2; index++)
                ((ComboBoxItem)resolution.Items[index]).IsEnabled = currentHostSettings?.SupportedCaptureScales is not { } scales || scales.Contains(index);
            capabilityNote.Text = mac ? "The Mac selects a supported format on connection." : "Changes apply on the next connection.";
        }
        bool loading = true;
        void Refresh()
        {
            loading = true;
            try
            {
                codec.SelectedIndex = mediaPreferences.Codec switch { "hevc" => 1, "av1" => 2, _ => 0 };
                depth.SelectedIndex = mediaPreferences.BitDepth == 10 ? 1 : 0;
                chroma.IsOn = mediaPreferences.Chroma444;
                audioCodec.SelectedIndex = mediaPreferences.AudioCodec switch { "aac-eld" => 1, "pcm-s16le" => 2, _ => 0 };
                audioChannels.SelectedIndex = mediaPreferences.AudioChannels switch { 1 => 0, 6 => 2, 8 => 3, _ => 1 };
                bitrate.SelectedIndex = Array.IndexOf(RequestedBitrates, mediaPreferences.TargetBitrate);
                resolution.SelectedIndex = (int)mediaPreferences.CaptureScale;
                UpdateViewerStreamStatus();
            }
            finally { loading = false; }
        }
        Refresh();
        TrackMediaControls(panel, Refresh);
        refreshStreamControls = RefreshAvailability;
        panel.Loaded += (_, _) => RefreshAvailability();
        codec.SelectionChanged += (_, _) => { if (!loading && codec.SelectedIndex >= 0) ChangeMedia(mediaPreferences with { Codec = codec.SelectedIndex switch { 1 => "hevc", 2 => "av1", _ => "auto" } }); };
        depth.SelectionChanged += (_, _) => { if (!loading && depth.SelectedIndex >= 0) ChangeMedia(mediaPreferences with { BitDepth = depth.SelectedIndex == 1 ? 10 : 8 }); };
        chroma.Toggled += (_, _) => { if (!loading) ChangeMedia(mediaPreferences with { Chroma444 = chroma.IsOn }); };
        bitrate.SelectionChanged += (_, _) => { if (!loading && bitrate.SelectedIndex >= 0) ChangeMedia(mediaPreferences with { TargetBitrate = RequestedBitrates[bitrate.SelectedIndex] }); };
        resolution.SelectionChanged += (_, _) => { if (!loading && resolution.SelectedIndex >= 0) ChangeMedia(mediaPreferences with { CaptureScale = resolution.SelectedIndex }); };
        audioCodec.SelectionChanged += (_, _) => { if (!loading && audioCodec.SelectedIndex >= 0) ChangeMedia(mediaPreferences with { AudioCodec = audioCodec.SelectedIndex switch { 1 => "aac-eld", 2 => "pcm-s16le", _ => "auto" } }); };
        audioChannels.SelectionChanged += (_, _) => { if (!loading && audioChannels.SelectedIndex >= 0) ChangeMedia(mediaPreferences with { AudioChannels = audioChannels.SelectedIndex switch { 0 => 1, 2 => 6, 3 => 8, _ => 2 } }); };
        panel.Children.Add(SettingsGroup("Video format", new StackPanel { Spacing = 10, Children = {
            codec, depth, SettingsControls.SwitchRow(chroma), capabilityNote } }));
        panel.Children.Add(SettingsGroup("Audio format", new StackPanel { Spacing = 10, Children = { audioCodec, audioChannels,
            SettingsNote("Macs use AAC-ELD stereo. Surround requires a Windows desktop and matching audio outputs.") } }));
        panel.Children.Add(BuildMacCompatibilitySettings());
        return panel;
    }

    // The host owns these values. Render its replies without writing them back or
    // applying one computer's virtual desktop preferences on a different computer.
    private Expander BuildSharedStreamOptions(out Action update)
    {
        var content = new StackPanel { Spacing = 8 };
        var section = SettingsGroup("Shared stream", content);
        var note = SettingsNote("Changes apply to everyone watching this host.");
        content.Children.Add(note);
        bool loading = false;
        (ToggleSwitch Toggle, Grid Row) Add(string title, Func<SettingsChange, bool, SettingsChange> change)
        {
            var toggle = new ToggleSwitch();
            var row = SettingsControls.Row(title, toggle, title);
            content.Children.Add(row);
            toggle.Toggled += (_, _) =>
            {
                if (loading || !toggle.IsEnabled || locked || currentCatalog is null || outbound is null) return;
                Send(MessageKind.ChangeSettings, change(new(++commandToken, null, null, null, null), toggle.IsOn));
            };
            return (toggle, row);
        }
        var speed = Add("Prioritize encoding speed", (request, on) => request with { PrioritizeSpeed = on });
        var stage = Add("Virtual display for apps", (request, on) => request with { VirtualDisplay = on });
        var desktop = Add("Virtual desktop", (request, on) => request with { VirtualDesktop = on });
        var launch = Add("Open apps on the virtual desktop", (request, on) => request with { VirtualDesktopApps = on });
        var sound = Add("Send audio", (request, on) => request with { SendAudio = on });
        var status = SettingsNote("");
        content.Children.Add(status);
        void Show((ToggleSwitch Toggle, Grid Row) control, bool? value, bool enabled)
        {
            control.Row.Visibility = value.HasValue ? Visibility.Visible : Visibility.Collapsed;
            control.Toggle.IsEnabled = enabled && !locked;
            control.Toggle.IsOn = value == true;
        }
        void Refresh()
        {
            section.Visibility = currentHostSettings is null ? Visibility.Collapsed : Visibility.Visible;
            if (currentHostSettings is not { } host || loading) return;
            loading = true;
            try
            {
                bool windows = currentCatalog?.EffectiveMacFeatures is { IsWindowsHost: true };
                bool paired = host.SessionPaired == true;
                bool writable = !windows || paired;
                note.Text = writable ? "Changes apply to everyone watching this host." : "Pair with this PC to change the shared stream.";
                var values = host.Settings;
                Show(speed, values.PrioritizeSpeed, writable);
                Show(stage, values.VirtualDisplay, writable && host.VirtualDisplayAvailable);
                Show(desktop, values.VirtualDesktop, paired && host.VirtualDesktopAvailable != false);
                Show(launch, values.VirtualDesktop == true ? values.VirtualDesktopApps : null, paired && host.VirtualDesktopAvailable != false);
                Show(sound, values.SendAudio, writable && host.AudioAvailable != false);
                status.Text = host.VirtualDisplayAvailable || host.VirtualDisplayNote is null ? "" : host.VirtualDisplayNote;
                status.Visibility = status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            }
            finally { loading = false; }
        }
        update = Refresh;
        Refresh();
        return section;
    }

    private void ChangeMedia(ViewerMediaPreferences next)
    {
        next = next.Validated();
        if (next == mediaPreferences) return;
        bool redraw = mediaPreferences.Renderer != next.Renderer || mediaPreferences.VSync != next.VSync;
        bool requestsChanged = mediaPreferences.TargetBitrate != next.TargetBitrate || mediaPreferences.CaptureScale != next.CaptureScale;
        mediaPreferences = next;
        mediaPreferencesChanged?.Invoke();
        if (redraw) ScalingFilterChanged();
        if (requestsChanged) { streamRequestsSent = false; ApplyViewerStreamRequests(); }
    }

    private StackPanel BuildLocalPlaybackSettings()
    {
        var renderer = SettingsControls.DropDown("SDR renderer", ["Automatic", "Windows compositor", "Direct2D (Direct3D 11)"]);
        var vsync = SettingsControls.DropDown("DirectX presentation", ["Renderer default", "Sync to display refresh", "Low latency"]);
        var hardware = new ToggleSwitch { Header = "Use hardware video decoding" };
        var output = new ComboBox { Header = "Audio output on this PC", HorizontalAlignment = HorizontalAlignment.Stretch,
            DisplayMemberPath = nameof(AudioEndpointChoice.Name) };
        bool loading = true;
        var video = new StackPanel { Spacing = 10, Children = {
            PlaybackHeading("Video playback"), renderer, vsync,
            SettingsNote("Renderer and presentation changes apply live."),
            SettingsControls.Preference(hardware, SettingsNote("Applies on the next connection.")) } };
        var audio = new StackPanel { Spacing = 10, Children = {
            PlaybackHeading("Audio output"), output,
            SettingsNote("Audio output changes take effect on the next connection.") } };
        var videoCard = new Border { Child = video, Padding = new(16), CornerRadius = new(8), BorderThickness = new(1),
            Style = (Style)Application.Current.Resources["HostSettingsCard"] };
        var audioCard = new Border { Child = audio, Padding = new(16), CornerRadius = new(8), BorderThickness = new(1),
            Style = (Style)Application.Current.Resources["HostSettingsCard"] };
        var panel = new StackPanel { Spacing = 12, Children = { videoCard, audioCard } };
        void ApplySurfaces()
        {
            AppAppearance.ApplySurface(videoCard, appPreferences.Current);
            AppAppearance.ApplySurface(audioCard, appPreferences.Current);
        }
        panel.Loaded += (_, _) => { appPreferences.Changed += ApplySurfaces; ApplySurfaces(); };
        panel.Unloaded += (_, _) => appPreferences.Changed -= ApplySurfaces;
        panel.ActualThemeChanged += (_, _) => ApplySurfaces();
        void Refresh()
        {
            loading = true;
            try
            {
                renderer.SelectedIndex = mediaPreferences.Renderer;
                vsync.SelectedIndex = mediaPreferences.VSync;
                hardware.IsOn = mediaPreferences.HardwareDecoding;
                var endpoints = AudioEndpoints.Playback(mediaPreferences.AudioEndpoint);
                output.ItemsSource = endpoints;
                output.SelectedItem = endpoints.First(device => device.Id == mediaPreferences.AudioEndpoint);
            }
            finally { loading = false; }
        }
        Refresh();
        TrackMediaControls(panel, Refresh);
        renderer.SelectionChanged += (_, _) => { if (!loading && renderer.SelectedIndex >= 0) ChangeMedia(mediaPreferences with { Renderer = renderer.SelectedIndex }); };
        vsync.SelectionChanged += (_, _) => { if (!loading && vsync.SelectedIndex >= 0) ChangeMedia(mediaPreferences with { VSync = vsync.SelectedIndex }); };
        hardware.Toggled += (_, _) => { if (!loading) ChangeMedia(mediaPreferences with { HardwareDecoding = hardware.IsOn }); };
        output.SelectionChanged += (_, _) => { if (!loading && output.SelectedItem is AudioEndpointChoice endpoint) ChangeMedia(mediaPreferences with { AudioEndpoint = endpoint.Id }); };
        return panel;
    }

    private void TrackMediaControls(FrameworkElement panel, Action refresh)
    {
        panel.Loaded += (_, _) => { mediaPreferencesChanged += refresh; refresh(); };
        panel.Unloaded += (_, _) => mediaPreferencesChanged -= refresh;
    }

    private static ComboBox StreamChoice(string header, string[] labels)
    {
        var choice = new ComboBox { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (string label in labels) choice.Items.Add(new ComboBoxItem { Content = label });
        return choice;
    }

    private static TextBlock PlaybackHeading(string title) => new() { Text = title, FontSize = 19,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };

    private void ApplyViewerStreamRequests()
    {
        if (streamRequestsSent || locked || outbound is null || currentCatalog is null || currentHostSettings is not { } host) return;
        if (host.SessionPaired == false && currentCatalog.EffectiveMacFeatures is { IsWindowsHost: true }) return;
        streamRequestsSent = true;
        if (mediaPreferences.StreamRequest(host) is { } request)
            Send(MessageKind.ChangeSettings, request with { Token = ++commandToken });
    }
}
