using System.Drawing;
using System.Text.Json;
using Sill.Windows.Desktop;
using Sill.Windows.Protocol;
using Sill.Windows.Video;
using Sill.Windows.Audio;
using Sill.Windows.Files;

namespace Sill.Windows.Host;

internal sealed class StreamHost : IAsyncDisposable
{
    private readonly string name;
    private readonly string ffmpeg;
    private readonly bool synthetic;
    private readonly string? fileDestination;
    private Func<VideoProfile, byte[]>? generatedVideoFrame;
    private Func<bool>? generatedHdrAvailable;
    private CaptureTarget? fixtureWindow;
    private readonly Func<byte[]> signedInfo;
    private readonly HostPreferencesStore preferences;
    private readonly VirtualDesktop virtualDesktop;
    private bool virtualDesktopAvailable;
    private string virtualDesktopNote;
    private bool displaySetupActive;
    private volatile bool separateDisplays;
    private readonly HostInputFixture? inputFixture;
    private RemotePen? pen;
    private string virtualDesktopSnapshot = "\n\n";
    private Rectangle virtualDisplayBounds;
    private string? observedVirtualOutput;
    private long nextWindowFit;
    private VirtualDisplayMode? sessionDisplayMode;
    private long firstViewerAt, stagingStarted;
    private bool stagingUnavailable;
    private readonly bool simulatedDisplay;

    internal StreamHost(string name, string ffmpeg, bool synthetic, Func<byte[]> signedInfo, string? stateDirectory = null,
        bool? audioCapability = null, IClipboardAccess? clipboardFixture = null, string? fileDestination = null,
        ISharedWindowPlatform? windowFixture = null, HostInputFixture? inputFixture = null,
        Func<IVirtualDisplayBackend>? displayFixture = null)
    {
        this.name = name;
        this.ffmpeg = ffmpeg;
        this.synthetic = synthetic;
        if (!synthetic && inputFixture is not null) throw new ArgumentException("Input fixtures require a synthetic host.", nameof(inputFixture));
        this.inputFixture = inputFixture;
        this.fileDestination = synthetic ? fileDestination : fileDestination ?? FileDestination.Downloads();
        this.clipboardFixture = synthetic && clipboardFixture is not null;
        clipboard = clipboardFixture ?? new WindowsHostClipboard(() => clipboardOwner);
        this.signedInfo = signedInfo;
        formatSupport = VideoFormatSupport.ProbeAsync(ffmpeg, lifetime.Token);
        if (!synthetic && displayFixture is not null) throw new ArgumentException("Display fixtures require a synthetic session.", nameof(displayFixture));
        simulatedDisplay = displayFixture is not null;
        (virtualDesktopAvailable, virtualDesktopNote) = synthetic
            ? (simulatedDisplay, simulatedDisplay ? "Simulated virtual display." : "Virtual desktop is unavailable in generated-picture sessions.") : VirtualDisplayDriver.Probe();
        audioAvailable = audioCapability ?? true;
        audioAacAvailable = audioCapability ?? FdkAacEncoder.Available;
        if (!synthetic && windowFixture is not null) throw new ArgumentException("Window fixtures require a synthetic session.", nameof(windowFixture));
        this.windowFixture = windowFixture;
        windowSize = windowFixture is null ? new(desktop) : new(windowFixture);
        desktopApps = new(() => windowFixture is null ? new SharedWindowSize(desktop) : new SharedWindowSize(windowFixture));
        virtualDesktop = new(displayFixture ?? (() => VirtualDisplayDriver.OpenForSession(separateDisplays)), () =>
        {
            lock (gate) return desktopApps.Restore() & (!windowSize.HasStage || windowSize.Restore());
        }, beforeShutdown: () =>
        {
            lock (gate) return desktopApps.Restore() & windowSize.RestoreAfterSharing();
        }, keepActiveMode: true);
        preferences = new(synthetic ? null : stateDirectory);
        var saved = preferences.Load();
        settings = saved.Settings with { SendAudio = audioAvailable && saved.Settings.SendAudio,
            VirtualDesktop = virtualDesktopAvailable && saved.Settings.VirtualDesktop,
            VirtualDisplay = virtualDesktopAvailable && saved.Settings.VirtualDisplay };
        fitSharedWindows = saved.FitSharedWindows;
        pointerSpeed = saved.PointerSpeed;
        touchInput = saved.TouchInput;
        separateDisplays = saved.SeparateDisplays;
        highResolutionDisplay = saved.HighResolutionDisplay;
        hardwareEncoding = saved.HardwareEncoding;
        audioEndpoint = saved.AudioEndpoint;
        shareClipboard = !synthetic && saved.ShareClipboard;
        clipboardImages = saved.ClipboardImages;
        shareFiles = !synthetic && saved.ShareFiles;
    }

    internal static StreamHost CreateClipboardFixture(string name, string ffmpeg, Func<byte[]> signedInfo, IClipboardAccess clipboard)
        => new(name, ffmpeg, true, signedInfo, audioCapability: false, clipboardFixture: clipboard);

    internal void RefreshHostInfo()
    {
        lock (gate)
        {
            var info = signedInfo();
            foreach (var peer in peers) peer.Send(MessageKind.MacInfo, info);
        }
    }

    internal static StreamHost CreateGeneratedVideoFixture(string name, string ffmpeg, Func<byte[]> signedInfo,
        Func<VideoProfile, byte[]> frame, Func<bool> hdrAvailable)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(hdrAvailable);
        return new(name, ffmpeg, true, signedInfo, audioCapability: false)
        { generatedVideoFrame = frame, generatedHdrAvailable = hdrAvailable };
    }

    internal static StreamHost CreateWindowVideoFixture(string name, string ffmpeg, Func<byte[]> signedInfo, CaptureTarget target)
    {
        Native.GetWindowThreadProcessId(target.NativeId, out uint owner);
        if (target.Kind != CaptureTargetKind.Window || target.NativeId == 0 || owner != (uint)Environment.ProcessId ||
            target.ExpectedProcessId != owner)
            throw new ArgumentException("A capture fixture must be a window owned by the current process.", nameof(target));
        // Retain the isolated catalog, input, clipboard, audio and preference behavior.
        // Capture is restricted to this process-owned HWND, including owner validation in the worker.
        return new(name, ffmpeg, true, signedInfo, audioCapability: false)
        {
            fixtureWindow = target,
            generatedHdrAvailable = () => Viewer.HdrViewerSurface.GetDisplayInfo(target.NativeId).Enabled && GraphicsCaptureWorker.IsSupported
        };
    }

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(350);
    private readonly SemaphoreSlim refreshRequested = new(0, 1);
    private long resizeDue;
    private bool highResolutionDisplay;
    private readonly object gate = new();
    private readonly DesktopCatalog desktop = new();
    private readonly SharedWindowSize windowSize;
    private readonly VirtualDesktopApps desktopApps;
    private readonly ISharedWindowPlatform? windowFixture;
    private bool fitSharedWindows;
    private bool hardwareEncoding;
    private nint hdrMonitor;
    private long nextHdrDisplayCheck;
    private bool hdrDisplayActive;
    private string runningEncoder = "";
    private readonly HostViewports<Peer> viewports = new();
    private readonly DesktopApps apps = new();
    private DesktopMenus? menus;
    private bool menuActionPending;
    private readonly HashSet<Peer> peers = [];
    private readonly Queue<RecordingActivity> recordingEvents = new();
    private readonly string launchId = Guid.NewGuid().ToString("D");
    private readonly CancellationTokenSource lifetime = new();
    private static readonly string HostVersion = typeof(StreamHost).Assembly.GetName().Version!.ToString(3);
    private const int MaxPeers = 4;
    private static readonly DesktopWindow[] TestWindows = [new(1, "Test pattern", "Sill", "sill.test", new(0, 0, 640, 360), 0, 0)];
    private static readonly DesktopDisplay[] TestDisplays = [new("test", "Test display", new(0, 0, 640, 360), true, 0)];
    private IReadOnlyList<DesktopWindow> windows = [];
    private uint? focusedWindowId;
    private IReadOnlyList<DesktopDisplay> displays = [];
    private IReadOnlyList<DesktopApp> installedApps = [];
    private byte[] appListPayload = "[]"u8.ToArray();
    private StreamSettings settings = new();
    private SourceChoice source;
    private DesktopDisplay? selectedDisplay;
    private string? DisplayId => selectedDisplay?.Id;
    private Peer? inputOwner;
    private int pointerSpeed;
    private bool touchInput;
    private long savePointerAt;
    private bool interactive;
    private volatile bool pairingVisible;
    private volatile bool sharingPaused;
    internal bool SharingPaused => sharingPaused;

    internal void SetSharingPaused(bool paused)
    {
        lock (gate)
        {
            if (sharingPaused == paused) return;
            sharingPaused = paused;
            if (peers.Count == 0) return;
            RefreshDesktop();
            SendCatalogIfChanged();
        }
    }
    private bool shareClipboard;
    private bool shareFiles;
    private Func<CancellationToken, Task<IReadOnlyList<string>>>? pickFiles;
    private bool pickerOpen;
    internal Action<uint?, TransferPoint?, IReadOnlyList<string>>? FilesReceived { get; set; }

    internal bool ShareFiles { get { lock (gate) return shareFiles; } }
    internal void SetShareFiles(bool enabled)
    {
        lock (gate)
        {
            enabled &= fileDestination is not null;
            if (shareFiles == enabled) return;
            shareFiles = enabled;
            if (!enabled) StopFileTransfers("off");
            SavePreferences();
            SendCatalogIfChanged();
        }
    }
    internal Func<CancellationToken, Task<IReadOnlyList<string>>>? PickFiles
    {
        get { lock (gate) return pickFiles; }
        set { lock (gate) { pickFiles = value; SendCatalogIfChanged(); } }
    }
    private bool clipboardImages = true;
    private readonly IClipboardAccess clipboard;
    private readonly bool clipboardFixture;
    private nint clipboardOwner;
    private uint clipboardSequence;
    private long clipboardGeneration;
    private bool clipboardReadPending;
    private uint clipboardRetrySequence;
    private long clipboardRetryAt;
    private CaptureConfiguration? configuration;
    private FfmpegVideoSource? video;
    private CancellationTokenSource? videoCancellation;
    private Task? videoTask;
    private long generation;
    private long lastKeyframeRequest = -1000;
    private DateTimeOffset retryVideoAt;
    private DateTimeOffset refreshAppsAt;
    private bool scanningApps;
    private PendingLaunch? pendingLaunch;
    private sealed record PendingLaunch(Peer Peer, DesktopApps.Entry? Entry, long Deadline, HashSet<uint> Previous, bool OnDesktop)
    {
        internal bool Started { get; set; }
        internal DesktopWindow? Target { get; set; }
        internal long MoveDeadline { get; set; }
    }
    private string? videoError;
    private bool hdrFailed;
    private bool av1Failed, advancedVideoFailed;
    private readonly Task<VideoFormatSupport> formatSupport;
    private VideoFormatSupport Formats => formatSupport.IsCompletedSuccessfully ? formatSupport.Result : new(false, false, false);
    private byte[]? snapshot;
    private Task? maintenance;
    private Task? pointerTask;
    private Task? imagesTask;
    private Task? cursorImageTask;
    private long imagesGeneration;
    private Point? lastPointerPosition;
    private double? lastPointerX, lastPointerY;
    private bool pointerKnown;
    private Peer? lastPointerDriver;
    private CancellationTokenSource? audioCancellation;
    private Task? audioTask;
    private long audioGeneration;
    private ushort audioEpoch;
    private DateTimeOffset retryAudioAt;
    private string? audioError;
    private int? audioProcessId;
    private readonly bool audioAvailable;
    private readonly bool audioAacAvailable;
    private string? audioEndpoint, audioConfiguration;
    private (string Id, long At, AudioPcmLayout Layout)? audioLayoutCache;
    private long audioRoutingVersion;

    internal void Start()
    {
        maintenance = Task.Run(MaintainAsync);
        if (!synthetic || inputFixture is not null) pointerTask = Task.Run(SamplePointerAsync);
        if (!synthetic)
        {
            imagesTask = Task.Run(SampleImagesAsync);
            cursorImageTask = Task.Run(SampleCursorImageAsync);
        }
    }

    internal (int Devices, string? VideoError) Status
    {
        get { lock (gate) return (peers.Count, videoError); }
    }

    internal HostState State
    {
        get
        {
            lock (gate)
                return new(settings, shareClipboard, preferences.Persistent, preferences.Error, peers.Count, videoError,
                    runningEncoder.Length != 0 && configuration is { } running ? new(running.Profile.Width, running.Profile.Height,
                        running.Profile.Fps, running.Profile.Bitrate / 1_000_000,
                        running.Profile.DynamicRange == VideoDynamicRange.Hlg, runningEncoder,
                        running.Profile.Codec == VideoCodec.Av1 ? "AV1" : "HEVC", running.Profile.EffectiveBitDepth,
                        running.Profile.Chroma444 ? "4:4:4" : "4:2:0") : null, audioAvailable, AudioNote(),
                    virtualDesktopAvailable, VirtualDisplayStatus(), clipboardImages,
                    Array.AsReadOnly(peers.Where(peer => peer.Recording).Select(peer => new RecordingDevice(peer.DeviceName)).ToArray()),
                    Array.AsReadOnly(recordingEvents.Reverse().ToArray()));
        }
    }

    internal void ChangeSettings(SettingsChange changes)
    {
        lock (gate) ApplySettings(changes);
    }

    private void ApplySettings(SettingsChange changes, Peer? requestingPeer = null)
    {
        var previous = settings;
        settings = settings.Apply(changes) with { SendAudio = audioAvailable && (changes.SendAudio ?? settings.SendAudio),
            VirtualDesktop = virtualDesktopAvailable && (changes.VirtualDesktop ?? settings.VirtualDesktop),
            VirtualDisplay = virtualDesktopAvailable && (changes.VirtualDisplay ?? settings.VirtualDisplay) };
        if (settings != previous)
        {
            if (previous.VirtualDisplay != settings.VirtualDisplay)
            {
                stagingStarted = 0;
                stagingUnavailable = false;
            }
            if (previous.VirtualDisplay && !settings.VirtualDisplay) windowSize.RestoreAfterSharing();
            if (!settings.VirtualDesktop || !settings.VirtualDesktopApps)
            {
                if (pendingLaunch is { OnDesktop: true }) CancelPendingLaunch();
                desktopApps.Restore();
            }
            if (previous.VirtualDesktop && !settings.VirtualDesktop && (interactive || DisplayId == VirtualDesktopStops.Choice))
            {
                UpdateDisplays(displays.Where(display => display.Id != VirtualDesktopStops.Choice).ToArray());
                SendCatalogIfChanged();
            }
            UpdateVirtualDesktop(false);
            SavePreferences();
            if (peers.Count > 0) { UpdateVideo(); UpdateAudio(); }
        }
        foreach (var peer in peers)
            if (settings != previous || peer == requestingPeer)
                SendSettings(peer, peer == requestingPeer ? changes.Token : null);
    }

    internal bool FitSharedWindows { get { lock (gate) return fitSharedWindows; } }
    internal bool HighResolutionDisplay { get { lock (gate) return highResolutionDisplay; } }
    internal bool SeparateDisplays => separateDisplays;
    internal void SetSeparateDisplays(bool enabled)
    {
        lock (gate)
        {
            if (separateDisplays == enabled) return;
            separateDisplays = enabled;
            SavePreferences();
        }
    }

    internal bool TryBeginDisplaySetup()
    {
        lock (gate)
        {
            if (synthetic || displaySetupActive || peers.Count != 0 || virtualDesktop.Busy || lifetime.IsCancellationRequested)
                return false;
            return displaySetupActive = true;
        }
    }

    internal void FinishDisplaySetup(bool enable)
    {
        lock (gate)
        {
            if (!displaySetupActive) return;
            displaySetupActive = false;
            if (lifetime.IsCancellationRequested) return;
            (virtualDesktopAvailable, virtualDesktopNote) = VirtualDisplayDriver.Probe();
            if (enable || !virtualDesktopAvailable)
                ApplySettings(new(null, null, null, null, null, VirtualDesktop: enable));
        }
    }

    internal void SetHighResolutionDisplay(bool enabled)
    {
        lock (gate)
        {
            if (highResolutionDisplay == enabled) return;
            // The next session reads the new limit when it creates its display.
            highResolutionDisplay = enabled;
            SavePreferences();
        }
    }
    internal Viewport? LatestViewport { get { lock (gate) return viewports.Latest; } }

    internal void SetFitSharedWindows(bool enabled)
    {
        lock (gate)
        {
            if (fitSharedWindows == enabled) return;
            fitSharedWindows = enabled;
            if (!enabled && !settings.VirtualDisplay) windowSize.RestoreAfterSharing();
            SavePreferences();
        }
    }

    internal bool HardwareEncoding { get { lock (gate) return hardwareEncoding; } }
    internal void SetHardwareEncoding(bool enabled)
    {
        lock (gate)
        {
            if (enabled == hardwareEncoding) return;
            hardwareEncoding = enabled;
            if (enabled) FfmpegVideoSource.ResetEncoderPreference(ffmpeg);
            SavePreferences();
            StopVideo();
            if (peers.Count != 0) UpdateVideo();
        }
    }

    internal string? AudioEndpoint { get { lock (gate) return audioEndpoint; } }
    internal void SetAudioEndpoint(string? endpoint)
    {
        if (endpoint is not null && !AudioEndpoints.ValidId(endpoint)) throw new ArgumentException("Invalid audio endpoint.", nameof(endpoint));
        lock (gate)
        {
            if (audioEndpoint == endpoint) return;
            audioEndpoint = endpoint;
            StopAudio();
            SavePreferences();
        }
    }
    internal (int Speed, bool Touch, bool Failed) PointerOptions
    {
        get { lock (gate) return (pointerSpeed, touchInput, touchInput && peers.Any(peer => peer.Input.TouchFailed)); }
    }

    internal void SetPointerOptions(int speed, bool asTouch)
    {
        if (speed is < 2 or > 30) throw new ArgumentOutOfRangeException(nameof(speed));
        lock (gate)
        {
            if (pointerSpeed == speed && touchInput == asTouch) return;
            bool modeChanged = touchInput != asTouch;
            if (modeChanged) ReleaseInput();
            pointerSpeed = speed;
            touchInput = asTouch;
            foreach (var peer in peers) peer.Input.ConfigurePointer(speed, asTouch);
            if (modeChanged) SavePreferences();
            else savePointerAt = Environment.TickCount64 + 250;
        }
    }

    private void SavePreferences()
    {
        savePointerAt = 0;
        preferences.Save(new(settings, shareClipboard, fitSharedWindows, hardwareEncoding, audioEndpoint,
            clipboardImages, shareFiles, highResolutionDisplay, pointerSpeed, touchInput, separateDisplays));
    }

    internal void SetPairingVisible(bool visible)
    {
        if (pairingVisible == visible)
            return;
        lock (gate)
        {
            pairingVisible = visible;
            if (peers.Count != 0)
            {
                RefreshDesktop();
                SendCatalogIfChanged();
            }
        }
    }

    internal void SetClipboard(bool enabled, nint owner)
    {
        lock (gate)
        {
            bool changed = shareClipboard != ((!synthetic || clipboardFixture) && enabled);
            shareClipboard = (!synthetic || clipboardFixture) && enabled;
            clipboardOwner = owner;
            clipboardGeneration++;
            clipboardSequence = clipboard.SequenceNumber;
            if (!shareClipboard)
                foreach (var peer in peers)
                {
                    peer.Clipboard = false;
                    peer.Outbox.ClearClipboard();
                }
            if (changed) SavePreferences();
            SendCatalogIfChanged();
        }
    }

    internal void SetClipboardImages(bool enabled)
    {
        lock (gate)
        {
            if (clipboardImages == enabled) return;
            clipboardImages = enabled;
            clipboardGeneration++;
            clipboardSequence = clipboard.SequenceNumber;
            foreach (var peer in peers) peer.Outbox.ClearClipboard();
            SavePreferences();
            SendCatalogIfChanged();
        }
    }

    // Closing the host releases the clipboard window without changing the saved preference.
    internal void ReleaseClipboardOwner()
    {
        lock (gate) clipboardOwner = 0;
    }

    internal async Task RunSessionAsync(Stream stream, CancellationToken ct, bool remoteRoute = false, string? pairedName = null, bool paired = true)
    {
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        using var firstMessage = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
        firstMessage.CancelAfter(TimeSpan.FromSeconds(5));
        var hello = await Wire.ReadAsync(stream, 8192, firstMessage.Token).ConfigureAwait(false);
        if (hello is null)
            return;
        var greeting = hello.Kind == MessageKind.Hello ? Wire.Decode<DeviceHello>(hello.Payload) : null;
        if (greeting is null || greeting.Protocol is not (null or 1))
        {
            await Wire.WriteAsync(stream, MessageKind.Goodbye, Wire.Encode(new
            {
                reason = "update", message = "This host requires Sill protocol version 1.", reconnect = false
            }), firstMessage.Token).ConfigureAwait(false);
            return;
        }

        using var peer = new Peer(connection, CurrentInputTarget, inputFixture)
        {
            RemoteRoute = remoteRoute,
            Paired = paired,
            SupportsHlg = greeting.SupportsHlg,
            VideoCapabilities = greeting.VideoCapabilities,
            AudioOffers = greeting.Audio,
            AudioMaximumChannels = greeting.AudioChannels is 1 or 2 or 6 or 8 ? greeting.AudioChannels.Value : 2,
            TakesFiles = greeting.Files is >= 1,
            PairedName = string.IsNullOrWhiteSpace(pairedName) ? null : RecordingReport.CleanName(pairedName)
        };
        if (fileDestination is not null)
        {
            peer.FileReceiver = new FileTransferReceiver(fileDestination, (message, token) => SendFile(peer, message, token),
                (incoming, token) =>
                {
                    lock (gate)
                    {
                        if (token.IsCancellationRequested || !CanShareFiles(peer)) return Task.FromResult(false);
                        peer.FileDrop = incoming.Drop;
                        peer.FileDropWindow = incoming.DropWindowID;
                        return Task.FromResult(true);
                    }
                }, (_, paths) =>
                {
                    if (CanShareFiles(peer)) FilesReceived?.Invoke(peer.FileDropWindow, peer.FileDrop, paths);
                }, () => CanShareFiles(peer));
            peer.FileSender = new FileTransferSender((message, token) => SendFile(peer, message, token));
        }
        Task input = Task.CompletedTask, output = Task.CompletedTask;
        try
        {
            if (!TryJoin(peer))
            {
                await Wire.WriteAsync(stream, MessageKind.Goodbye, Wire.Encode(new
                {
                    reason = "busy", message = "This host has reached its connection limit.", reconnect = true
                }), firstMessage.Token).ConfigureAwait(false);
                return;
            }
            output = peer.Outbox.WriteAsync(stream, () => !peer.Cancelled && DesktopAvailable(),
                () => CanSendClipboard(peer), connection.Token, kind => CanSendImage(peer, kind));
            input = ReadSessionAsync(stream, peer, connection.Token);
            var finished = await Task.WhenAny(input, output).WaitAsync(connection.Token).ConfigureAwait(false);
            await finished.ConfigureAwait(false);
        }
        finally
        {
            // Cancellation callbacks and file cleanup can block or fail. Revoke
            // access and release the shared desktop before waiting for either.
            var cancellation = connection.CancelAsync();
            Detach(peer);
            await Task.WhenAll(cancellation, DrainSessionAsync(input, output),
                peer.FileSender?.DisposeAsync().AsTask() ?? Task.CompletedTask,
                peer.FileReceiver?.DisposeAsync().AsTask() ?? Task.CompletedTask).ConfigureAwait(false);
        }
    }

    private bool TryJoin(Peer peer)
    {
        lock (gate)
        {
            if (displaySetupActive || peer.Cancelled || peers.Count >= MaxPeers) return false;
            var hostInfo = signedInfo();
            if (peers.Count == 0)
            {
                RefreshDesktop(admittingFirstPeer: true);
                firstViewerAt = Environment.TickCount64;
            }
            peer.Input.ConfigurePointer(pointerSpeed, touchInput);
            peers.Add(peer);
            // Reclaim an output awaiting window restoration before the removal worker
            // resumes. A fresh output still waits briefly for the first viewport.
            if (peers.Count == 1 && virtualDesktop.OwnedMode.HasValue) UpdateVirtualDesktop(false);
            imagesGeneration++;
            if (configuration != RequestedCapture()) StopVideo();
            peer.Send(MessageKind.WindowList, Catalog(peer.Paired), interactive);
            SendSettings(peer);
            peer.Send(MessageKind.MacInfo, hostInfo);
            SendApps(peer);
            RequestKeyframe(peer);
            return true;
        }
    }

    private void Detach(Peer peer)
    {
        lock (gate)
        {
            if (!peers.Remove(peer)) return;
            RecordClosed(peer);
            if (pendingLaunch?.Peer == peer) CancelPendingLaunch();
            if (lastPointerDriver == peer) lastPointerDriver = null;
            imagesGeneration++;
            viewports.Remove(peer);
            if (inputOwner == peer) ReleaseInput();
            if (peers.Count != 0) return;
            pen?.Dispose();
            pen = null;
            viewports.Clear();
            source = default;
            snapshot = null;
            StopVideo();
            StopAudio();
            desktopApps.Restore();
            windowSize.RestoreAfterSharing();
            nextWindowFit = resizeDue = 0;
            stagingStarted = 0;
            stagingUnavailable = false;
            selectedDisplay = null;
            observedVirtualOutput = null;
            virtualDisplayBounds = Rectangle.Empty;
            displays = [];
            UpdateVirtualDesktop();
        }
    }

    private static async Task DrainSessionAsync(Task input, Task output)
    {
        try { await Task.WhenAll(input, output).ConfigureAwait(false); }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    // Called under gate. Revocation can precede removal from the session list.
    private bool IsCurrent(Peer peer) => !peer.Cancelled && !lifetime.IsCancellationRequested && peers.Contains(peer);

    private async Task ReadSessionAsync(Stream stream, Peer peer, CancellationToken ct)
    {
        while (true)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var message = await Wire.ReadAsync(stream, Wire.MaxClientPayload, timeout.Token,
                CanSendClipboard(peer) && clipboardImages && peer.ClipboardImages ? Wire.MaxClipboardPayload : 0).ConfigureAwait(false);
            if (message is null)
                return;
            ct.ThrowIfCancellationRequested();
            if (message.Kind == MessageKind.Clipboard)
                await ReceiveClipboardAsync(peer, Wire.Decode<ClipboardMessage>(message.Payload), ct).ConfigureAwait(false);
            else if (message.Kind == MessageKind.FileTransfer && peer.FileReceiver is not null)
            {
                var control = FileTransferCodec.DecodeControl(message.Payload);
                if (control is null) { await peer.FileReceiver.StopAsync("damaged", true, ct).ConfigureAwait(false); continue; }
                if (control.Op == "pick") _ = PickAndSendAsync(peer, control, ct);
                else
                {
                    if (control.Op is "answer" or "ack" or "done" or "cancel") peer.FileSender?.HandleControl(control);
                    if (control.Op is "offer" or "end" or "cancel") await peer.FileReceiver.HandleControlAsync(control, ct).ConfigureAwait(false);
                }
            }
            else if (message.Kind == MessageKind.FileChunk && peer.FileReceiver is not null)
            {
                var chunk = FileTransferCodec.DecodeChunk(message.Payload);
                if (chunk is null) await peer.FileReceiver.StopAsync("damaged", true, ct).ConfigureAwait(false);
                else await peer.FileReceiver.HandleChunkAsync(chunk, ct).ConfigureAwait(false);
            }
            else lock (gate)
            {
                if (IsCurrent(peer)) Handle(peer, message);
            }
        }
    }

    private bool CanShareFiles(Peer peer)
    {
        lock (gate) return IsCurrent(peer) && peer.Paired && shareFiles && interactive && DesktopAvailable();
    }

    private ValueTask SendFile(Peer peer, WireMessage message, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var control = message.Kind == MessageKind.FileTransfer ? FileTransferCodec.DecodeControl(message.Payload) : null;
        bool notice = control is { Op: "cancel" } or { Op: "answer", Accept: false };
        long version;
        lock (gate)
        {
            if (!IsCurrent(peer) || (!notice && !CanShareFiles(peer))) throw new OperationCanceledException("File sharing is unavailable.");
            version = peer.FileGeneration;
            if (!peer.Outbox.Add(message.Kind, message.Payload, canSend: notice ? null : () => CanShareFiles(peer) && Interlocked.Read(ref peer.FileGeneration) == version))
                throw new IOException("The connection's output queue is full.");
        }
        return ValueTask.CompletedTask;
    }

    private void StopFileTransfers(string reason)
    {
        foreach (var peer in peers)
        {
            Interlocked.Increment(ref peer.FileGeneration);
            if (peer.FileReceiver is not null) _ = peer.FileReceiver.StopAsync(reason, true);
            if (peer.FileSender is not null) _ = peer.FileSender.CancelAsync();
            try { peer.PickCancellation?.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task PickAndSendAsync(Peer peer, FileTransferControl control, CancellationToken ct)
    {
        if (control.Transfer is not uint id) return;
        Func<CancellationToken, Task<IReadOnlyList<string>>>? picker;
        string? refused = null;
        lock (gate)
        {
            picker = pickFiles;
            if (!CanShareFiles(peer) || !peer.TakesFiles || picker is null) refused = "off";
            else if (pickerOpen || peer.FileSender?.IsSending == true) refused = "busy";
            else if (Environment.TickCount64 - peer.LastPick < 5000) refused = "rate";
            else pickerOpen = true;
        }
        if (refused is not null)
        {
            try { await SendFile(peer, FileTransferCodec.Control(new("cancel", Transfer: id, Reason: refused)), ct); }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
            return;
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lock (gate) { peer.PickCancellation = timeout; if (!CanShareFiles(peer)) timeout.Cancel(); }
            timeout.CancelAfter(TimeSpan.FromSeconds(180));
            timeout.Token.ThrowIfCancellationRequested();
            var selected = await picker!(timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
            timeout.CancelAfter(Timeout.InfiniteTimeSpan);
            if (selected.Count == 0 || !CanShareFiles(peer))
                await SendFile(peer, FileTransferCodec.Control(new("cancel", Transfer: id, Reason: selected.Count == 0 ? "nothingChosen" : "off")), ct);
            else if (peer.FileSender is not null)
                await peer.FileSender.SendAsync(selected, null, timeout.Token, id, asked: true).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            try { await SendFile(peer, FileTransferCodec.Control(new("cancel", Transfer: id,
                Reason: error is OperationCanceledException ? "cancelled" : "cantRead")), ct); }
            catch (Exception sendError) when (sendError is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
        finally { lock (gate) { pickerOpen = false; peer.PickCancellation = null; peer.LastPick = Environment.TickCount64; } }
    }

    private void Handle(Peer peer, WireMessage message)
    {
        // Stock Sill counts both kinds in MacPointer.seen, including input rejected after a lock.
        if (message.Kind is MessageKind.Input or MessageKind.Pen)
            Interlocked.Increment(ref peer.InputSeen);
        if (message.Kind == MessageKind.ClientStats)
        {
            if (RecordingReport.TryParse(message.Payload, out var recording, out var device))
            {
                peer.DeviceName = peer.PairedName ?? device;
                if (recording != peer.Recording)
                {
                    peer.Recording = recording;
                    if (peer.RecordingChanges < int.MaxValue) peer.RecordingChanges++;
                }
                if (peer.RecordingChanges > 0 && (peer.LastRecordingEvent is null ||
                    Environment.TickCount64 - peer.LastRecordingEvent >= 10000))
                    RecordEvent(peer, recording ? "started" : "stopped");
            }
            return;
        }
        if (message.Kind == MessageKind.Ping && message.Payload.Length is 8 or 16)
        {
            // Eight bytes measure latency. A 16-byte nonce acknowledges a clipboard write.
            if (message.Payload.Length == 16 && peer.SuppressClipboardReceipt)
                peer.SuppressClipboardReceipt = false;
            else
                peer.Send(MessageKind.Pong, message.Payload);
            return;
        }
        if (!interactive || !DesktopAvailable())
            return;
        switch (message.Kind)
        {
            case MessageKind.SelectSource:
                var choice = SourceChoice.Parse(message.Payload);
                if (choice is { } next &&
                    (next.Kind != SourceKind.Window || windows.Any(window => window.Id == next.Id)))
                {
                    if (next != source) Select(next);
                    else
                    {
                        CancelPendingLaunch();
                        if (!synthetic && next.Kind == SourceKind.Window) desktop.RestoreIfMinimized(next.Id);
                        RequestRefresh();
                    }
                }
                break;
            case MessageKind.NextDisplay:
                SelectDisplay(message.Payload);
                break;
            case MessageKind.KeyframeRequest when message.Payload.Length == 0:
                RequestKeyframe(peer);
                break;
            case MessageKind.Viewport:
                var previousSize = viewports.Latest;
                if (Wire.Decode<Viewport>(message.Payload) is { } viewport &&
                    viewports.TryUpdate(peer, viewport, interactive && DesktopAvailable(), out bool restore))
                {
                    peer.Viewport = viewport;
                    if (restore && !settings.VirtualDisplay) windowSize.RestoreAfterSharing();
                    if (sessionDisplayMode is null && (settings.VirtualDesktop || settings.VirtualDisplay))
                        UpdateVirtualDesktop();
                    // Fit the leading edge immediately and commit the last size even for short bursts.
                    long now = Environment.TickCount64;
                    if (viewports.Latest is { } latest && source.Kind == SourceKind.Window &&
                        (previousSize is null || previousSize.Width != latest.Width || previousSize.Height != latest.Height || previousSize.Scale != latest.Scale))
                    {
                        if (now >= nextWindowFit && ApplyWindowViewport()) nextWindowFit = now + 64;
                        resizeDue = now + 120;
                        RequestRefresh();
                    }
                }
                break;
            case MessageKind.ChangeSettings:
                if (Wire.Decode<SettingsChange>(message.Payload) is { } changes)
                {
                    if (peer.Paired) ApplySettings(changes, peer);
                    else SendSettings(peer, changes.Token);
                }
                break;
            case MessageKind.Input when !synthetic || inputFixture is not null:
                ReceiveInput(peer, message.Payload);
                break;
            case MessageKind.Pen when pen is { IsSupported: true }:
                ReceivePen(peer, message.Payload);
                break;
            case MessageKind.Gesture when !synthetic && message.Payload.Length <= 512:
                if (pen?.HasContact != true && inputOwner?.Input.HasHeldInput != true && Wire.Decode<TrackpadGesture>(message.Payload) is { Gesture: { } actionName } gesture)
                    peer.Input.Gesture(actionName, gesture.Fingers);
                break;
            case MessageKind.WindowCommand when !synthetic:
                if (Wire.Decode<WindowCommand>(message.Payload) is { Action: { } action } command)
                    desktop.Command(command.Id, action);
                break;
            case MessageKind.LaunchApp when !synthetic || (simulatedDisplay && windowFixture is not null):
                if (Wire.Decode<AppRequest>(message.Payload) is { BundleID: { Length: > 0 and <= 128 } id })
                    BeginLaunch(peer, id);
                break;
            case MessageKind.FetchMenu when message.Payload.Length <= 4096:
                if (Wire.Decode<MenuRequest>(message.Payload) is { } fetch)
                    SendMenu(peer, fetch);
                break;
            case MessageKind.PressMenuItem when message.Payload.Length <= 4096:
                if (Wire.Decode<MenuRequest>(message.Payload) is { } request)
                    PressMenu(peer, request);
                break;
        }
    }

    private void RecordClosed(Peer peer)
    {
        if (peer.Recording || peer.RecordingChanges > 0)
            RecordEvent(peer, peer.Recording ? "disconnected" : "stopped");
    }

    private void RecordEvent(Peer peer, string action)
    {
        bool saysRecording = action != "stopped";
        int additional = Math.Max(0, peer.RecordingChanges - (saysRecording != peer.RecordingLogged ? 1 : 0));
        string verb = action switch { "started" => "started recording", "stopped" => "stopped recording", _ => "disconnected while recording" };
        string suffix = additional > 0 ? $" ({additional} additional changes)" : "";
        recordingEvents.Enqueue(new(DateTimeOffset.Now, $"{peer.DeviceName} {verb}.{suffix}"));
        if (recordingEvents.Count > 64) recordingEvents.Dequeue();
        peer.RecordingLogged = action == "started";
        peer.RecordingChanges = 0;
        peer.LastRecordingEvent = Environment.TickCount64;
    }

    private void Select(SourceChoice next, bool placementFailed = false, bool keepPendingLaunch = false)
    {
        if (!keepPendingLaunch) CancelPendingLaunch();
        desktopApps.Restore();
        ReleaseInput();
        StopFileTransfers("cancelled");
        windowSize.RestoreAfterSharing();
        source = next;
        nextWindowFit = resizeDue = 0;
        if (!synthetic && next.Kind == SourceKind.Window) desktop.RestoreIfMinimized(next.Id);
        stagingStarted = 0;
        stagingUnavailable = placementFailed;
        imagesGeneration++;
        foreach (var peer in peers) peer.Outbox.ClearAssets();
        hdrFailed = false;
        av1Failed = advancedVideoFailed = false;
        retryVideoAt = retryAudioAt = default;
        pointerKnown = false;
        lastPointerDriver = null;
        StopVideo();
        ApplyWindowViewport();
        RequestRefresh();
        UpdateAudio();
        SendCatalogIfChanged();
    }

    private void SelectDisplay(byte[] payload)
    {
        if (source.Kind != SourceKind.Desktop || displays.Count < 2)
            return;
        int current = DisplayNumber() - 1;
        int? selected = payload.Length == 0 ? (current + 1) % displays.Count + 1 : Wire.Decode<DisplayRequest>(payload)?.Number;
        if (selected is not { } number || number < 1 || number > displays.Count)
            return;
        if (number == current + 1) return;
        selectedDisplay = displays[number - 1];
        Select(source);
    }

    private int DisplayNumber()
    {
        for (int i = 0; i < displays.Count; i++)
            if (displays[i].Id == DisplayId)
                return i + 1;
        return displays.Count == 0 ? 0 : 1;
    }

    private InputTarget? CurrentInputTarget()
    {
        if (!interactive || !DesktopAvailable()) return null;
        if (synthetic)
        {
            if (inputFixture is null) return null;
            if (source.Kind == SourceKind.Window && windows.FirstOrDefault(window => window.Id == source.Id) is { } item)
                return new(item.CaptureBounds, (nint)item.Id);
            return source.Kind == SourceKind.Desktop && selectedDisplay is { } test && !test.Bounds.IsEmpty ? new(test.Bounds) : null;
        }
        if (source.Kind == SourceKind.Window && settings.VirtualDisplay && !stagingUnavailable && !StageReady()) return null;
        if (source.Kind == SourceKind.Window && desktop.ResolveWindow(source.Id) is { } window)
            return new(window.CaptureBounds, window.Handle);
        if (source.Kind == SourceKind.Desktop && selectedDisplay is { } selected &&
            (selected.Id == VirtualDesktopStops.Choice ? virtualDesktop.DisplayName : selected.Id) is { } name &&
            desktop.ResolveDisplay(name) is { } display && display.Handle == selected.Handle)
            return new(display.Bounds);
        return null;
    }

    private void ReceivePen(Peer peer, byte[] payload)
    {
        if (pen is null || PenInput.Parse(payload) is not { } input) return;
        if (inputOwner != peer)
        {
            // Only hover or a new stroke can take an idle pointer from another viewer.
            if (input.Phase is not (PenPhase.Hover or PenPhase.Down) || pen.HasContact ||
                inputOwner?.Input.HasHeldInput == true) return;
            SetInputOwner(peer);
        }
        if (peer.Input.HasHeldButtons) return;
        if (pen.Input(input)) RecordRemotePointer(peer);
    }

    private void ReceiveInput(Peer peer, byte[] payload)
    {
        if (payload.Length > 32 * 1024)
            return;
        var root = Wire.Decode<JsonElement>(payload);
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1)
            return;
        var input = root.EnumerateObject().First();
        if (input.Value.ValueKind != JsonValueKind.Object)
            return;
        if (inputOwner != peer && (pen?.HasContact == true || inputOwner?.Input.HasHeldInput == true))
            return;
        if (pen?.HasContact == true && input.Name is "pointer" or "scroll") return;
        switch (input.Name)
        {
            case "pointer" when Wire.Decode<InputPointer>(input.Value) is { _0: { } action, X: { } x, Y: { } y }:
                if (action != "move") SetInputOwner(peer);
                if (pen?.IsInRange == true) pen.ReleaseAll();
                if (peer.Input.Pointer(action, x, y)) RecordRemotePointer(peer);
                else if (inputOwner == peer && action is "leftUp" or "rightUp") ReleaseInput();
                break;
            case "scroll" when Wire.Decode<InputScroll>(input.Value) is { X: { } sx, Y: { } sy, Dx: { } dx, Dy: { } dy }:
                SetInputOwner(peer);
                if (pen?.IsInRange == true) pen.ReleaseAll();
                if (peer.Input.Scroll(sx, sy, dx, dy)) RecordRemotePointer(peer);
                break;
            case "text" when Wire.Decode<InputText>(input.Value) is { _0: { } text }:
                SetInputOwner(peer);
                peer.Input.Text(text);
                break;
            case "key" when Wire.Decode<InputKey>(input.Value) is { HidUsage: { } usage, Down: { } down, Modifiers: { } modifiers }:
                SetInputOwner(peer);
                if (!peer.Input.Key(usage, down, modifiers) && !down) ReleaseInput();
                break;
        }
    }

    private void RecordRemotePointer(Peer peer)
    {
        if (synthetic) return;
        if (lastPointerDriver != peer) lastPointerDriver?.Input.ResetPointer();
        lastPointerDriver = peer;
        lastPointerPosition = DesktopSession.CursorPosition();
        if (peer.Input.AdjustedPointer) peer.PointerKnown = false;
    }

    private async Task SamplePointerAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(34));
        while (await timer.WaitForNextTickAsync(lifetime.Token).ConfigureAwait(false))
        {
            lock (gate)
            {
                if (pen?.IsInRange == true && !pen.TargetAcceptsInput()) pen.ReleaseAll();
                if (inputOwner?.Input is { HasHeldInput: true } input && !input.TargetAcceptsInput())
                    ReleaseInput();
                if (synthetic || peers.Count == 0 || !interactive || pairingVisible || configuration is null)
                    continue;
                var cursor = DesktopSession.CursorPosition();
                if (lastPointerPosition != cursor)
                {
                    lastPointerPosition = cursor;
                    lastPointerDriver?.Input.ResetPointer();
                    lastPointerDriver = null;
                }
                double? x = null, y = null;
                if (cursor is { } point && CurrentInputTarget() is { } target && target.Bounds.Contains(point) &&
                    (target.WindowHandle == 0 || Native.GetAncestor(Native.WindowFromPoint(new Native.POINT { X = point.X, Y = point.Y }), 2) == target.WindowHandle))
                {
                    x = Math.Round((point.X - target.Bounds.Left) / (double)Math.Max(1, target.Bounds.Width - 1), 4);
                    y = Math.Round((point.Y - target.Bounds.Top) / (double)Math.Max(1, target.Bounds.Height - 1), 4);
                }
                if (pointerKnown && lastPointerX == x && lastPointerY == y && peers.All(peer => peer.PointerKnown))
                    continue;
                pointerKnown = true;
                lastPointerX = x;
                lastPointerY = y;
                foreach (var peer in peers)
                {
                    peer.PointerKnown = true;
                    if (peer != lastPointerDriver || peer.Input.AdjustedPointer)
                    {
                        if (peer == lastPointerDriver) peer.Input.PointerReported();
                        peer.Outbox.SetPointer(Wire.Encode(new { x, y, inside = x is not null, seen = peer.InputSeen }));
                    }
                }
            }
        }
    }

    private async Task SampleImagesAsync()
    {
        var iconTimes = new Dictionary<string, long>(StringComparer.Ordinal);
        long knownGeneration = -1;
        while (!lifetime.IsCancellationRequested)
        {
            DesktopWindow? window;
            DesktopApp? app;
            SourceChoice selected;
            FfmpegVideoSource.WindowPreview? preview;
            long current;
            lock (gate)
            {
                current = imagesGeneration;
                if (knownGeneration != current || iconTimes.Count > 2300)
                {
                    iconTimes.Clear();
                    knownGeneration = current;
                }
                bool available = peers.Count != 0 && interactive && DesktopAvailable();
                long now = Environment.TickCount64;
                selected = source;
                preview = available && selected.Kind == SourceKind.Window ? video?.TakePreview() : null;
                bool NeedsIcon(string id) => !iconTimes.TryGetValue(id, out var previous) || now - previous >= 300000;
                window = available ? windows.FirstOrDefault(w => NeedsIcon(w.BundleID)) : null;
                if (window is not null) iconTimes[window.BundleID] = now;
                app = available ? installedApps.FirstOrDefault(a => NeedsIcon(a.BundleID)) : null;
                if (app is not null) iconTimes[app.BundleID] = now;
            }

            if (preview is not null)
            {
                var jpeg = await DesktopImages.ThumbnailAsync(preview.Pixels, preview.Width, preview.Height).ConfigureAwait(false);
                if (jpeg is not null)
                    SendImageIfCurrent(current, MessageKind.Thumbnail, DesktopImages.ThumbnailPayload(selected.Id, jpeg),
                        null, null, selected);
            }
            if (window is not null && DesktopAvailable())
            {
                var icon = await apps.IconAsync(window.BundleID).ConfigureAwait(false);
                if (icon is null && window.Executable is { } executable)
                    icon = await DesktopImages.FileIconAsync(executable).ConfigureAwait(false);
                if (icon is not null)
                    SendImageIfCurrent(current, MessageKind.AppIcon, DesktopImages.IconPayload(window.BundleID, icon), window, null, null);
            }
            if (app is not null && DesktopAvailable())
            {
                var icon = await apps.IconAsync(app.BundleID).ConfigureAwait(false);
                if (icon is not null)
                    SendImageIfCurrent(current, MessageKind.AppIcon, DesktopImages.IconPayload(app.BundleID, icon), null, app.BundleID, null);
            }
            await Task.Delay(window is not null || app is not null ? 40 : 200, lifetime.Token).ConfigureAwait(false);
        }
    }

    private async Task SampleCursorImageAsync()
    {
        nint cursorHandle = 0;
        int retryCursor = 0;
        long knownGeneration = -1;
        while (!lifetime.IsCancellationRequested)
        {
            long current;
            SourceChoice selected;
            bool wanted;
            lock (gate)
            {
                current = imagesGeneration;
                if (current != knownGeneration) { cursorHandle = 0; knownGeneration = current; }
                selected = source;
                wanted = peers.Count != 0 && interactive && DesktopAvailable() && configuration is not null && selected.Kind != SourceKind.None;
            }
            if (wanted && DesktopAvailable())
            {
                if (Interlocked.Exchange(ref retryCursor, 0) != 0) cursorHandle = 0;
                InputTarget? sampledTarget = null;
                bool allowed = false;
                var cursor = await DesktopImages.CursorAsync(cursorHandle, snapshot =>
                {
                    lock (gate)
                    {
                        sampledTarget = CurrentInputTarget();
                        allowed = imagesGeneration == current && source == selected && configuration is not null &&
                            sampledTarget is not null && DesktopCursorScope.Allows(sampledTarget, snapshot);
                        return allowed;
                    }
                }).ConfigureAwait(false);
                if (!allowed) cursorHandle = 0;
                if (cursor is { } shape && sampledTarget is { } target)
                {
                    bool CanSendCursor()
                    {
                        lock (gate)
                        {
                            bool valid = imagesGeneration == current && source == selected && configuration is not null &&
                                CurrentInputTarget() is { } activeTarget && activeTarget == target &&
                                DesktopCursorScope.Matches(target, shape.Cursor.Handle, activeTarget, DesktopImages.CurrentCursor());
                            if (!valid) Interlocked.Exchange(ref retryCursor, 1);
                            return valid;
                        }
                    }
                    if (SendImageIfCurrent(current, MessageKind.CursorShape, shape.Payload, null, null, selected,
                        shape.Standard, CanSendCursor)) cursorHandle = shape.Cursor.Handle;
                }
            }
            await Task.Delay(100, lifetime.Token).ConfigureAwait(false);
        }
    }

    private bool SendImageIfCurrent(long current, MessageKind kind, byte[] payload, DesktopWindow? window, string? appId, SourceChoice? selected,
        bool? standardCursor = null, Func<bool>? cursorCanSend = null)
    {
        lock (gate)
        {
            if (imagesGeneration != current || !interactive || !DesktopAvailable() || peers.Count == 0 ||
                (window is not null && !windows.Any(w => w.Id == window.Id && w.Handle == window.Handle && w.ProcessId == window.ProcessId)) ||
                (appId is not null && !installedApps.Any(a => a.BundleID == appId)) ||
                (selected is not null && (source != selected || configuration is null)) ||
                (cursorCanSend is not null && !cursorCanSend())) return false;
            foreach (var peer in peers)
            {
                if (kind == MessageKind.CursorShape && standardCursor is { } standard) peer.Outbox.AddCursorShape(payload, standard, cursorCanSend);
                else peer.Outbox.AddAsset(kind, payload);
            }
            return true;
        }
    }

    private bool CanSendImage(Peer peer, WireMessage message)
    {
        lock (gate)
        {
            if (!IsCurrent(peer) || !interactive || !DesktopAvailable()) return false;
            if (message.Kind == MessageKind.CursorShape) return configuration is not null && source.Kind != SourceKind.None;
            if (message.Kind == MessageKind.Thumbnail && message.Payload.Length > 4)
            {
                uint id = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(message.Payload);
                return source.Kind == SourceKind.Window && source.Id == id && configuration is not null && windows.Any(w => w.Id == id);
            }
            if (message.Kind == MessageKind.AppIcon && message.Payload.Length > 2)
            {
                int length = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(message.Payload);
                if (length == 0 || length >= message.Payload.Length - 2) return false;
                string id = System.Text.Encoding.UTF8.GetString(message.Payload, 2, length);
                return windows.Any(w => w.BundleID == id) || installedApps.Any(a => a.BundleID == id);
            }
            return false;
        }
    }

    private void SetInputOwner(Peer peer)
    {
        if (inputOwner == peer)
            return;
        ReleaseInput();
        inputOwner = peer;
    }

    private void ReleaseInput()
    {
        pen?.ReleaseAll();
        inputOwner?.Input.ReleaseAll();
        inputOwner = null;
    }

    private DesktopWindow? MenuWindow() => source.Kind switch
    {
        SourceKind.Window => windows.FirstOrDefault(window => window.Id == source.Id),
        SourceKind.Desktop when !synthetic => windows.FirstOrDefault(window => window.Handle == Native.GetForegroundWindow()),
        _ => null
    };

    private void SendMenu(Peer peer, MenuRequest request)
    {
        var window = MenuWindow();
        var tree = window is null ? null : (menus ??= new(desktop)).Snapshot(window.Id);
        if (request.Id is null)
        {
            peer.MenuSubscribed = true;
            peer.MenuVersion = tree?.Version;
            peer.Send(MessageKind.MacMenu, Wire.Encode(new
            {
                version = tree?.Version, app = window?.AppName, bundleID = window?.BundleID,
                menus = tree?.Items.Select(MenuItem) ?? [], answering = request.Token
            }));
            return;
        }

        var submenu = peer.MenuSubscribed && tree is not null && request.Version == tree.Version &&
            request.Id.Length <= 64 && request.Title is not null ? FindMenu(tree.Items, request.Id, request.Title) : null;
        if (submenu is { Children.Count: 0 } && request.Id.StartsWith("u", StringComparison.Ordinal) && window is not null && tree is not null)
        {
            QueueMenuAction(peer, request, window, tree.Version, expand: true);
            return;
        }
        peer.Send(MessageKind.MacMenu, Wire.Encode(new
        {
            version = tree?.Version, menu = request.Id, items = submenu?.Children?.Select(MenuItem),
            answering = request.Token, stale = submenu is null ? (bool?)true : null
        }));
    }

    private void PressMenu(Peer peer, MenuRequest request)
    {
        var window = MenuWindow();
        if (!peer.MenuSubscribed || window is null || request.Version is not (>= 1 and <= int.MaxValue) ||
            request.Id is not { Length: <= 64 } || request.Title is not { Length: <= 512 })
        {
            peer.Send(MessageKind.MacMenu, Wire.Encode(new { answering = request.Token, pressed = false }));
            return;
        }
        QueueMenuAction(peer, request, window, (int)request.Version.Value, expand: false);
    }

    // Called while holding the host gate. Only one user-triggered menu operation may be outstanding.
    private void QueueMenuAction(Peer peer, MenuRequest request, DesktopWindow window, int expectedVersion, bool expand)
    {
        if (menuActionPending)
        {
            if (expand)
                peer.Send(MessageKind.MacMenu, Wire.Encode(new
                {
                    version = expectedVersion, menu = request.Id, items = Array.Empty<object>(), answering = request.Token, stale = true,
                    note = "Another menu request is still being processed."
                }));
            else
                peer.Send(MessageKind.MacMenu, Wire.Encode(new
                {
                    answering = request.Token, pressed = false, note = "Another menu request is still being processed."
                }));
            return;
        }
        menuActionPending = true;
        var selectedSource = source;
        var service = menus ??= new(desktop);
        bool Authorized()
        {
            lock (gate)
            {
                var current = MenuWindow();
                return IsCurrent(peer) && peer.MenuSubscribed &&
                    interactive && DesktopAvailable() && source == selectedSource &&
                    current is not null && current.Id == window.Id && current.Handle == window.Handle && current.ProcessId == window.ProcessId;
            }
        }
        _ = Task.Run(() =>
        {
            var result = DesktopMenuActionResult.Rejected;
            try
            {
                if (Authorized())
                    result = service.PressWithResult(window.Id, expectedVersion, request.Id!, request.Title!, Authorized);
            }
            finally
            {
                lock (gate)
                {
                    menuActionPending = false;
                    if (IsCurrent(peer))
                    {
                        if (expand)
                            peer.Send(MessageKind.MacMenu, Wire.Encode(new
                            {
                                version = expectedVersion, menu = request.Id, items = Array.Empty<object>(), answering = request.Token, stale = true,
                                note = result == DesktopMenuActionResult.Unknown ? "The application did not confirm the menu request. Check the application before trying again." :
                                    result == DesktopMenuActionResult.Invoked ? "The menu is updating. Open it again to load its items." : "Refresh the menu to choose an available item."
                            }));
                        else
                            peer.Send(MessageKind.MacMenu, Wire.Encode(new
                            {
                                answering = request.Token, pressed = result == DesktopMenuActionResult.Invoked,
                                note = result == DesktopMenuActionResult.Unknown ? "The application did not confirm the menu command. Check the application before trying again." : null
                            }));
                    }
                }
            }
        });
    }

    private static DesktopMenuItem? FindMenu(IReadOnlyList<DesktopMenuItem> items, string id, string title)
    {
        foreach (var item in items)
        {
            if (item.Id == id && item.Title == title && item.Enabled && !item.Separator)
                return item;
            if (item.Children is { } children && FindMenu(children, id, title) is { } match)
                return match;
        }
        return null;
    }

    private static object MenuItem(DesktopMenuItem item) => item.Separator ? (object)new { separator = true } : new
    {
        item.Id, item.Title, item.Enabled, item.Key,
        mark = item.Checked ? "✓" : null, submenu = item.Children is not null
    };

    private async Task ReceiveClipboardAsync(Peer peer, ClipboardMessage? message, CancellationToken ct)
    {
        if (message is null || !peer.Paired) return;
        long clipboardVersion;
        lock (gate)
        {
            if (!IsCurrent(peer)) return;
            clipboardGeneration++;
            if (message.Stop == true)
            {
                peer.Clipboard = false; peer.ClipboardImages = false;
                peer.Outbox.ClearClipboard();
                return;
            }
            if (!shareClipboard || !interactive || !DesktopAvailable())
            {
                if (message.Text is not null || message.Image is not null) peer.SuppressClipboardReceipt = true;
                return;
            }
            if (!peer.Clipboard && !peers.Any(other => other.Clipboard && !other.Cancelled)) clipboardSequence = clipboard.SequenceNumber;
            bool imagesBefore = peer.ClipboardImages;
            if (message.Accepts is { } accepts) peer.ClipboardImages = accepts >= 2;
            else if (string.IsNullOrEmpty(message.Text) && message.Image is null) peer.ClipboardImages = false;
            peer.Clipboard = true;
            if (imagesBefore && !peer.ClipboardImages) peer.Outbox.ClearClipboard();
            if (message.Image is null)
            {
                if (message.Text is not { } text) return;
                bool written = Viewer.ViewerClipboardSync.ValidText(text) && peer.CanWriteClipboard() &&
                    IsCurrent(peer) && clipboard.TryWrite(text);
                peer.SuppressClipboardReceipt = !written;
                if (written)
                {
                    clipboardGeneration++;
                    clipboardSequence = clipboard.SequenceNumber;
                    BroadcastClipboard(text, null, peer);
                }
                return;
            }
            // Reject an opted-out peer before starting any image decoder.
            if (!clipboardImages || !ClipboardImage.IsImage(message.Image) || !peer.CanWriteClipboard() || !IsCurrent(peer))
            { peer.SuppressClipboardReceipt = true; return; }
            clipboardVersion = clipboardGeneration;
        }
        // Decode and prepare the native bitmap away from the host's input/video lock.
        // This reader waits for the commit before reading the following receipt ping.
        var dib = await Task.Run(() => ClipboardImage.TryToDib(message.Image, out var bitmap) ? bitmap : null, ct).ConfigureAwait(false);
        lock (gate)
        {
            bool written = dib is not null && clipboardVersion == clipboardGeneration && clipboardImages &&
                CanSendClipboard(peer) && clipboard.TryWriteImage(message.Image, dib);
            peer.SuppressClipboardReceipt = !written;
            if (written)
            {
                clipboardGeneration++;
                clipboardSequence = clipboard.SequenceNumber;
                BroadcastClipboard(null, message.Image, peer);
            }
        }
    }

    private bool CanSendClipboard(Peer peer)
    {
        lock (gate) return IsCurrent(peer) && peer.Paired && peer.Clipboard && shareClipboard && interactive && DesktopAvailable();
    }

    private void BroadcastClipboard(string? text, byte[]? image, Peer? except = null)
    {
        var payload = Wire.Encode(new ClipboardMessage(text, Image: image));
        if (payload.Length > (image is null ? Wire.MaxClientPayload : Wire.MaxClipboardPayload)) return;
        foreach (var peer in peers.Where(peer => peer.Clipboard && !peer.Cancelled && peer != except &&
            (image is null || clipboardImages && peer.ClipboardImages && image.Length <= (peer.RemoteRoute ? ClipboardImage.AwayBytes : ClipboardImage.MaxBytes))))
            peer.Send(MessageKind.Clipboard, payload);
    }

    private void RefreshClipboard()
    {
        if (clipboardReadPending || !shareClipboard || !interactive || !DesktopAvailable()) return;
        var recipients = peers.Where(peer => peer.Clipboard && !peer.Cancelled).ToArray();
        if (recipients.Length == 0) return;
        uint sequence = clipboard.SequenceNumber;
        if (sequence == clipboardSequence || sequence == clipboardRetrySequence && Environment.TickCount64 < clipboardRetryAt) return;
        long generation = clipboardGeneration;
        uint previousSequence = clipboardSequence;
        clipboardSequence = sequence;
        bool readImages = clipboardImages && recipients.Any(peer => peer.ClipboardImages);
        bool readAway = readImages && recipients.Any(peer => peer.ClipboardImages && peer.RemoteRoute);
        clipboardReadPending = true;
        var cancellation = lifetime.Token;
        _ = Task.Run(() => ReadClipboard(sequence, previousSequence, generation, recipients, readImages, readAway, cancellation));
    }

    private void ReadClipboard(uint sequence, uint previousSequence, long generation, Peer[] recipients, bool readImages, bool readAway,
        CancellationToken cancellation)
    {
        try
        {
            lock (gate)
            {
                if (generation != clipboardGeneration || !shareClipboard || !interactive || !DesktopAvailable() ||
                    !recipients.Any(peer => IsCurrent(peer) && peer.Clipboard)) return;
                readImages &= clipboardImages && recipients.Any(peer => IsCurrent(peer) && peer.ClipboardImages);
            }
            byte[]? image = null, awayImage = null, localPayload = null, awayPayload = null;
            string? text = null;
            if (readImages && clipboard.TryReadImage(out var copiedImage) && copiedImage is not null && !cancellation.IsCancellationRequested)
            {
                image = ClipboardImage.Fit(copiedImage);
                if (image is not null && readAway && image.Length > ClipboardImage.AwayBytes && !cancellation.IsCancellationRequested)
                    awayImage = ClipboardImage.Fit(image, ClipboardImage.AwayBytes);
            }
            if (image is null && !cancellation.IsCancellationRequested) clipboard.TryRead(out text);
            if (cancellation.IsCancellationRequested) return;
            if (image is not null)
            {
                localPayload = Wire.Encode(new ClipboardMessage(Image: image));
                if (awayImage is not null) awayPayload = Wire.Encode(new ClipboardMessage(Image: awayImage));
            }
            else if (Viewer.ViewerClipboardSync.ValidText(text)) localPayload = Wire.Encode(new ClipboardMessage(text));

            lock (gate)
            {
                if (cancellation.IsCancellationRequested || generation != clipboardGeneration || !shareClipboard ||
                    !interactive || !DesktopAvailable() || clipboard.SequenceNumber != sequence || clipboardSequence != sequence) return;
                if (localPayload is null)
                {
                    clipboardSequence = previousSequence;
                    clipboardRetrySequence = sequence;
                    clipboardRetryAt = Environment.TickCount64 + 5000;
                    return;
                }
                foreach (var peer in recipients)
                {
                    if (!IsCurrent(peer) || !peer.Clipboard) continue;
                    if (image is not null && (!clipboardImages || !peer.ClipboardImages)) continue;
                    var payload = image is not null && peer.RemoteRoute && image.Length > ClipboardImage.AwayBytes ? awayPayload : localPayload;
                    if (payload is not null && payload.Length <= (image is null ? Wire.MaxClientPayload : Wire.MaxClipboardPayload))
                        peer.Send(MessageKind.Clipboard, payload);
                }
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or
            System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception)
        {
            lock (gate)
            {
                if (generation == clipboardGeneration && clipboardSequence == sequence && !cancellation.IsCancellationRequested)
                {
                    clipboardSequence = previousSequence;
                    clipboardRetrySequence = sequence;
                    clipboardRetryAt = Environment.TickCount64 + 5000;
                }
            }
        }
        finally
        {
            lock (gate) clipboardReadPending = false;
        }
    }

    // Called under gate. A burst of source changes needs only the most recent target.
    private void RequestRefresh()
    {
        if (refreshRequested.CurrentCount == 0) refreshRequested.Release();
    }

    private async Task MaintainAsync()
    {
        long nextScan = Environment.TickCount64 + (long)PollInterval.TotalMilliseconds;
        while (!lifetime.IsCancellationRequested)
        {
            long due;
            lock (gate) due = resizeDue == 0 ? nextScan : Math.Min(resizeDue, nextScan);
            bool signal = await refreshRequested.WaitAsync((int)Math.Clamp(due - Environment.TickCount64, 0, 350),
                lifetime.Token).ConfigureAwait(false);
            lock (gate)
            {
                long now = Environment.TickCount64;
                if (savePointerAt != 0 && now >= savePointerAt) SavePreferences();
                if (resizeDue > now && now < nextScan) continue;
                if (now >= resizeDue) resizeDue = 0;
                if (now >= nextScan || !signal) nextScan = now + (long)PollInterval.TotalMilliseconds;
                // A busy or locked window retains its saved placement. Retry
                // restoration after resizing stops, including the final disconnect.
                if (peers.Count == 0 || source.Kind != SourceKind.Window ||
                    (!settings.VirtualDisplay && (!fitSharedWindows || viewports.Latest?.Scale is null)))
                    windowSize.RestoreAfterSharing();
                if (desktopApps.Restoring) desktopApps.Restore();
                UpdateVirtualDesktop();
                if (peers.Count == 0)
                    continue;
                RefreshDesktop();
                ApplyWindowViewport();
                RefreshClipboard();
                SendCatalogIfChanged();
                RefreshMenus();
                UpdateVideo();
                UpdateAudio();
            }
        }
    }

    internal static Viewport DefaultVirtualViewport => new(1920, 1080, 1, 60);

    private bool ApplyWindowViewport()
    {
        if (!interactive || source.Kind != SourceKind.Window || desktopApps.Restoring || (synthetic && windowFixture is null)) return false;
        if (settings.VirtualDisplay)
        {
            if (stagingUnavailable) return false;
            if (VirtualBoundsReady())
            {
                if (stagingStarted == 0) stagingStarted = Environment.TickCount64;
                windowSize.Apply(source.Id, viewports.Latest ?? DefaultVirtualViewport, virtualDisplayBounds);
                if (StageReady()) { stagingStarted = 0; return true; }
            }
            else stagingStarted = 0;
            // A maximized or fixed-size app may never fit. Keep the exact selected
            // window as the capture target instead of waiting indefinitely.
            if (virtualDesktop.Error is not null || (stagingStarted != 0 && Environment.TickCount64 - stagingStarted >= 9000))
            {
                stagingUnavailable = true;
                windowSize.RestoreAfterSharing();
                foreach (var peer in peers) SendSettings(peer);
            }
            return false;
        }
        if (!fitSharedWindows || viewports.Latest is not { Scale: not null } viewport) return false;
        windowSize.Apply(source.Id, viewport);
        return true;
    }

    private bool VirtualBoundsReady() => observedVirtualOutput is not null && observedVirtualOutput == virtualDesktop.DisplayName &&
        virtualDesktop.DisplayMode is { } mode && virtualDisplayBounds.Width == mode.Width && virtualDisplayBounds.Height == mode.Height;

    private void UpdateVirtualDesktop(bool notify = true)
    {
        // A single output belongs to the connected group. Rotation, source selection,
        // privacy pauses and a second viewer must never reconfigure the display.
        if (peers.Count == 0 || !virtualDesktopAvailable)
            sessionDisplayMode = null;
        else if (sessionDisplayMode is null && (settings.VirtualDesktop || settings.VirtualDisplay) &&
            !pairingVisible && (synthetic || DesktopSession.IsAvailable) &&
            (virtualDesktop.OwnedMode.HasValue || viewports.Latest is not null || Environment.TickCount64 - firstViewerAt >= 400))
        {
            var viewport = viewports.Latest ?? DefaultVirtualViewport;
            sessionDisplayMode = VirtualDisplayMode.ForViewer(viewport, settings.CaptureScale,
                RequestedFrameRate(), settings.VirtualDisplay, highResolutionDisplay);
        }
        virtualDesktop.SetDesired(sessionDisplayMode);
        string snapshot = $"{virtualDesktop.DisplayName}\n{virtualDesktop.DisplayMode}\n{virtualDesktop.Error}";
        if (snapshot != virtualDesktopSnapshot)
        {
            virtualDesktopSnapshot = snapshot;
            if (notify) foreach (var peer in peers) SendSettings(peer);
        }
    }

    private string? VirtualSize(Viewport? viewport)
    {
        var mode = virtualDesktop.DisplayMode ?? sessionDisplayMode;
        if (mode is null && viewport is not null) mode = VirtualDisplayMode.ForViewer(viewport,
            settings.CaptureScale, RequestedFrameRate(), settings.VirtualDisplay, highResolutionDisplay);
        if (mode is not { } size) return null;
        return $"{size.Width}x{size.Height}@1";
    }

    private bool StageReady() => VirtualBoundsReady() && windowSize.IsWithin(source.Id, virtualDisplayBounds);

    private string VirtualDisplayStatus()
    {
        if (virtualDesktop.Error is { } error) return error;
        if (peers.Count != 0 && sessionDisplayMode.HasValue && !settings.VirtualDisplay && !settings.VirtualDesktop)
            return "The empty display will disconnect with the last viewer.";
        if (peers.Count == 0 && virtualDesktopAvailable && (settings.VirtualDesktop || settings.VirtualDisplay))
            return virtualDesktop.OwnedDisplayName is null ? "The display connects when a viewer joins and is removed when the last viewer leaves."
                : "Removing the virtual display…";
        if (settings.VirtualDisplay && source.Kind == SourceKind.Window && !StageReady())
            return stagingUnavailable ? "This app could not move to the virtual display. Sharing its original window instead."
                : "Preparing the shared window on a virtual display. A resizable, restored window is required.";
        if (sessionDisplayMode is null) return virtualDesktopNote;
        if (virtualDesktop.DisplayMode is not { } mode || virtualDisplayBounds.IsEmpty)
            return "Waiting for Windows to activate the virtual display.";
        string size = $"{mode.Width} × {mode.Height} at {mode.Fps} Hz";
        if (source.Kind == SourceKind.Desktop && DisplayId == VirtualDesktopStops.Choice)
            return IsVirtualStream(configuration) ? $"Virtual display connected at {size}. Video is streaming." :
                videoError ?? $"Waiting for the first video frame from the virtual desktop ({size}).";
        return $"Virtual display connected at {size}.";
    }

    private bool IsVirtualStream(CaptureConfiguration? running)
    {
        if (running is null || runningEncoder.Length == 0 || virtualDesktop.DisplayName is null) return false;
        if (simulatedDisplay && running.Target.Kind == CaptureTargetKind.Synthetic)
            return source.Kind == SourceKind.Window ? StageReady() : DisplayId == VirtualDesktopStops.Choice;
        return running.Target.Kind == CaptureTargetKind.Window ? StageReady() :
            running.Target.Kind == CaptureTargetKind.VirtualMonitor && displays.Any(display =>
                display.Id == VirtualDesktopStops.Choice && display.Handle == running.Target.NativeId);
    }

    private void RefreshMenus()
    {
        if (!peers.Any(peer => peer.MenuSubscribed))
            return;
        var window = interactive ? MenuWindow() : null;
        var tree = window is null ? null : (menus ??= new(desktop)).Snapshot(window.Id);
        foreach (var peer in peers.Where(peer => peer.MenuSubscribed && peer.MenuVersion != tree?.Version))
            SendMenu(peer, new(null, null, null, null));
    }

    private void RefreshDesktop(bool admittingFirstPeer = false)
    {
        bool available = DesktopAvailable();
        bool changed = interactive != available;
        interactive = available;
        if (changed)
        {
            clipboardGeneration++;
            pointerKnown = false;
            lastPointerDriver = null;
        }
        if (!interactive)
        {
            if (changed) StopFileTransfers("locked");
            if (changed) imagesGeneration++;
            windowSize.Restore();
            desktopApps.Restore();
            ReleaseInput();
            StopVideo();
            StopAudio();
            windows = [];
            displays = [];
            installedApps = [];
            appListPayload = "[]"u8.ToArray();
            CancelPendingLaunch();
            refreshAppsAt = default;
            foreach (var peer in peers)
            {
                peer.Outbox.ClearAssets();
                if (changed) peer.Outbox.ClearDesktopData();
                peer.Clipboard = false;
                peer.Outbox.ClearClipboard();
                if (changed) SendApps(peer);
            }
            return;
        }
        if (pen is null && (admittingFirstPeer || peers.Count > 0) && !lifetime.IsCancellationRequested &&
            (!synthetic || inputFixture is not null))
            pen = new(CurrentInputTarget, inputFixture?.OpenPen(), inputFixture?.Pointer);
        IReadOnlyList<DesktopWindow> openWindows = synthetic ? TestWindows : desktop.RefreshWindows(apps.Current);
        if (windowFixture is not null)
            openWindows = windowFixture.Resolve(TestWindows[0].Id) is { } fixture ? [fixture] : [];
        focusedWindowId = synthetic ? null : FocusedWindowId(openWindows);
        windows = DesktopCatalog.ForSharing(openWindows, focusedWindowId, source.Kind == SourceKind.Window ? source.Id : null);
        var knownWhileAttaching = virtualDesktop.AwaitingIdentity ? displays : null;
        IReadOnlyList<DesktopDisplay> physicalDisplays = synthetic ? TestDisplays : desktop.Displays();
        if (simulatedDisplay && virtualDesktop.DisplayMode is { } mode && virtualDesktop.DisplayName is { } name)
            physicalDisplays = [.. physicalDisplays, new(name, "Fixture display", new Rectangle(4096, 0, mode.Width, mode.Height), false, (nint)3)];
        observedVirtualOutput = virtualDesktop.DisplayName;
        virtualDisplayBounds = observedVirtualOutput is null ? Rectangle.Empty :
            physicalDisplays.FirstOrDefault(display => VirtualDisplayDriver.SameSource(display.Id, observedVirtualOutput))?.Bounds ?? Rectangle.Empty;
        UpdateDisplays(VirtualDesktopStops.Build(physicalDisplays, settings.VirtualDesktop && virtualDesktop.Error is null,
            virtualDesktop.OwnedDisplayName, knownWhileAttaching));
        if (source.Kind == SourceKind.Window && !windows.Any(window => window.Id == source.Id))
        {
            // The old app can close while a requested replacement is starting.
            Select(default, keepPendingLaunch: true);
        }
        if (pendingLaunch is { } request)
        {
            if (!LaunchIsCurrent(request)) CancelPendingLaunch();
            else if (request.Started) CompleteLaunch(request);
        }
        if (!synthetic && !scanningApps && (admittingFirstPeer || peers.Count != 0) && DateTimeOffset.UtcNow >= refreshAppsAt)
        {
            scanningApps = true;
            refreshAppsAt = DateTimeOffset.UtcNow.AddSeconds(30);
            _ = Task.Run(RefreshAppsAsync);
        }
    }

    private void UpdateDisplays(IReadOnlyList<DesktopDisplay> available)
    {
        displays = available;
        var current = VirtualDesktopStops.Resolve(available, selectedDisplay);
        selectedDisplay = current ?? available.FirstOrDefault();
        // A new default is for the next explicit selection only. Never redirect
        // an active share or remote input when a monitor disappears.
        if (source.Kind == SourceKind.Desktop && current is null) Select(default);
    }

    private async Task RefreshAppsAsync()
    {
        try
        {
            var refreshed = await apps.RefreshAsync().ConfigureAwait(false);
            byte[] payload = Wire.Encode(refreshed.Select(app => new { name = Limit(app.Name, 96), app.BundleID }));
            lock (gate)
            {
                if (lifetime.IsCancellationRequested || !interactive || !DesktopAvailable() || refreshed.SequenceEqual(installedApps)) return;
                installedApps = refreshed;
                appListPayload = payload;
                foreach (var peer in peers) SendApps(peer);
            }
        }
        finally { lock (gate) scanningApps = false; }
    }

    private void CancelPendingLaunch() => pendingLaunch = null;

    private bool OpensOnDesktop() => settings.VirtualDesktop && settings.VirtualDesktopApps &&
        source.Kind == SourceKind.Desktop && DisplayId == VirtualDesktopStops.Choice &&
        VirtualBoundsReady() && IsVirtualStream(configuration);

    private void CompleteLaunch(PendingLaunch request)
    {
        if (request.Target is null && request.Entry is { } entry)
            request.Target = DesktopApps.LaunchedWindow(entry, windows, request.Previous, focusedWindowId);
        if (request.Target is not { } chosen) return;
        var target = windows.FirstOrDefault(w => w.Id == chosen.Id && w.Handle == chosen.Handle &&
            w.ProcessId == chosen.ProcessId && w.BundleID == chosen.BundleID);
        if (target is null) { CancelPendingLaunch(); return; }
        if (request.OnDesktop && OpensOnDesktop())
        {
            if (request.MoveDeadline == 0)
            {
                request.MoveDeadline = Environment.TickCount64 + 1500;
                if (target.Minimized && !synthetic) desktop.RestoreIfMinimized(target.Id);
            }
            if (desktopApps.Place(target, virtualDisplayBounds))
            {
                if (!synthetic) desktop.RaiseOnDisplay(target, virtualDisplayBounds);
                CancelPendingLaunch();
                return;
            }
            if (Environment.TickCount64 < request.MoveDeadline) return;
        }
        // A failed move has already timed out. Start direct window capture without
        // sending the same window through virtual staging a second time.
        Select(new(SourceKind.Window, target.Id), placementFailed: request.MoveDeadline != 0);
    }

    private bool LaunchIsCurrent(PendingLaunch request) =>
        ReferenceEquals(request, pendingLaunch) && Environment.TickCount64 < request.Deadline &&
        IsCurrent(request.Peer) && interactive && DesktopAvailable();

    private void BeginLaunch(Peer peer, string id)
    {
        bool onDesktop = OpensOnDesktop();
        // The iOS drawer also sends LaunchApp for an already open app on this desktop.
        if (onDesktop && windows.FirstOrDefault(w => w.BundleID == id) is { } running)
        {
            pendingLaunch = new(peer, null, Environment.TickCount64 + 15000, [], true)
                { Target = running, Started = true };
            RequestRefresh();
            return;
        }
        if (synthetic) return;
        if (!installedApps.Any(app => app.BundleID == id) || !apps.Current.Entries.TryGetValue(id, out var entry)) return;
        var request = pendingLaunch = new PendingLaunch(peer, entry, Environment.TickCount64 + 15000,
            windows.Select(window => window.Id).ToHashSet(), onDesktop);
        _ = Task.Run(async () =>
        {
            bool StillRequested() { lock (gate) return LaunchIsCurrent(request); }
            bool started = await apps.LaunchAsync(id, StillRequested).ConfigureAwait(false);
            lock (gate)
            {
                if (!ReferenceEquals(request, pendingLaunch)) return;
                if (started && LaunchIsCurrent(request)) { request.Started = true; RequestRefresh(); }
                else CancelPendingLaunch();
            }
        });
    }

    private bool DesktopAvailable() => !sharingPaused && !pairingVisible && (synthetic || DesktopSession.IsAvailable);

    private byte[] Catalog(bool paired = true) => Wire.Encode(new
    {
        macName = name,
        hostPlatform = "windows",
        windows = windows.Select(window => new
        {
            window.Id, title = Limit(window.Title, 256), appName = Limit(window.AppName, 96),
            window.BundleID, window.CaptureBounds.Width, window.CaptureBounds.Height
        }),
        active = (interactive ? source : default).ToWire(),
        focusedWindowID = interactive ? focusedWindowId : null,
        launchID = launchId, hostVersion = HostVersion, @protocol = 1, recordings = 1,
        locked = interactive ? (bool?)null : true, offConsole = interactive ? (bool?)null : true,
        clipboard = paired && interactive && shareClipboard ? (int?)(clipboardImages ? 2 : 1) : null,
        files = paired && interactive && shareFiles && fileDestination is not null ? (int?)(pickFiles is null ? 1 : 2) : null,
        gestures = interactive && !synthetic ? (int?)1 : null,
        pencil = interactive && pen?.IsSupported == true ? (int?)PenInput.Generation : null,
        desktopDisplays = displays.Count > 1 ? (int?)displays.Count : null,
        desktopDisplay = displays.Count > 1 ? (int?)DisplayNumber() : null,
        desktopDisplayNames = displays.Count > 1 ? displays.Select(display => display.Name) : null,
        desktopVirtual = displays.Count >= 2 && displays[^1].Id == VirtualDesktopStops.Choice ? (int?)displays.Count : null,
        videoCapabilities = Formats.ToPeer()
    });

    private static uint? FocusedWindowId(IReadOnlyList<DesktopWindow> openWindows)
    {
        nint foreground = Native.GetForegroundWindow();
        if (foreground == 0) return null;
        nint root = Native.GetAncestor(foreground, 2); // GA_ROOT
        var window = openWindows.FirstOrDefault(item => item.Handle == root);
        if (window is not null) return window.Id;
        nint owner = Native.GetAncestor(foreground, 3); // GA_ROOTOWNER for an owned dialog.
        return owner != root ? openWindows.FirstOrDefault(item => item.Handle == owner)?.Id : null;
    }

    private void SendCatalogIfChanged()
    {
        if (peers.Count == 0)
            return;
        var catalog = Catalog();
        if (catalog.AsSpan().SequenceEqual(snapshot))
            return;
        snapshot = catalog;
        byte[]? openCatalog = null;
        foreach (var peer in peers)
            peer.Send(MessageKind.WindowList, peer.Paired ? catalog : openCatalog ??= Catalog(false), interactive);
    }

    private void SendApps(Peer peer) => peer.Send(MessageKind.AppList, appListPayload, installedApps.Count != 0);

    private object AdvertisedSettings()
    {
        if (virtualDesktopAvailable && (!synthetic || windowFixture is not null)) return settings;
        var payload = JsonSerializer.SerializeToNode(settings, Wire.JsonOptions)!.AsObject();
        payload.Remove("virtualDesktopApps");
        return payload;
    }

    private void SendSettings(Peer peer, long? token = null) => peer.Send(MessageKind.HostSettings, Wire.Encode(new
    {
        settings = AdvertisedSettings(), persistent = preferences.Persistent, virtualDisplayAvailable = virtualDesktopAvailable,
        virtualDesktopAvailable, virtualDesktopNote = virtualDesktop.Error ?? virtualDesktopNote,
        virtualDesktopState = new { available = virtualDesktopAvailable && interactive && virtualDesktop.Error is null,
            shown = IsVirtualStream(configuration),
            size = VirtualSize(peer.Viewport), hz = virtualDesktop.DisplayMode?.Fps ?? 60,
            note = virtualDesktop.Error ?? (virtualDesktopAvailable ? null : virtualDesktopNote) },
        virtualDisplayNote = VirtualDisplayStatus(), softwareEncoder = runningEncoder is "libx265" or "libaom-av1",
        sessionPaired = peer.Paired, answering = token,
        settingsNote = preferences.Error,
        audioAvailable,
        audioNote = AudioNote(),
        supportedMaxFPS = new[] { 60, 120 },
        supportedBitrates = new[] { 4_000_000, 8_000_000, 15_000_000, 25_000_000, 40_000_000, 80_000_000, 150_000_000 },
        supportedCaptureScales = new[] { 1d, 2d },
        videoCapabilities = Formats.ToPeer(),
        stream = runningEncoder.Length != 0 && configuration is { } running ? new
        {
            running.Profile.Width, running.Profile.Height, running.Profile.Fps,
            mbps = running.Profile.Bitrate / 1_000_000, onVirtualDisplay = IsVirtualStream(running),
            hdr = running.Profile.DynamicRange == VideoDynamicRange.Hlg,
            codec = running.Profile.Codec == VideoCodec.Av1 ? "AV1 (experimental)" : running.Profile.DynamicRange == VideoDynamicRange.Hlg ? "HEVC Main 10 HLG" : "HEVC",
            bitDepth = running.Profile.EffectiveBitDepth,
            chroma = running.Profile.Chroma444 ? "4:4:4" : "4:2:0",
            encoder = runningEncoder
        } : null
    }));

    private static string Limit(string value, int limit) => value.Length <= limit ? value : value[..limit];

    private string? AudioNote()
    {
        if (!audioAvailable) return "Audio is unavailable in this session.";
        if (audioError is not null) return audioError;
        if (audioProcessId is not null && audioTask is { IsCompleted: false })
        {
            var formats = peers.Where(peer => peer.AudioCodec is not null).Select(peer =>
                peer.AudioCodec == AudioCodec.AacEld ? "AAC-ELD stereo" : peer.AudioChannels switch
                    { 1 => "PCM mono", 6 => "PCM 5.1", 8 => "PCM 7.1", _ => "PCM stereo" }).Distinct();
            return $"Streaming {string.Join(" and ", formats)} at 48 kHz.";
        }
        return !audioAacAvailable ? "PCM audio is available. AAC-ELD requires the optional fdk-aac.dll codec." : null;
    }

    private void UpdateAudio()
    {
        var window = source.Kind == SourceKind.Window && !synthetic ? windows.FirstOrDefault(window => window.Id == source.Id) : null;
        int? requestedProcess = source.Kind == SourceKind.Desktop ? 0 : window is { ProcessId: > 0 } &&
            window.ProcessId != Environment.ProcessId ? window.ProcessId : null;
        var previousRoutes = peers.Select(peer => (Peer: peer, Codec: peer.AudioCodec, Channels: peer.AudioChannels)).ToArray();
        foreach (var peer in peers)
        {
            string preference = settings.AudioCodec == "auto" && Math.Min(settings.AudioChannels, peer.AudioMaximumChannels) != 2
                ? AudioCodec.Pcm16 : settings.AudioCodec;
            peer.AudioCodec = AudioCodec.Negotiate(peer.AudioOffers, preference, audioAacAvailable);
            peer.AudioChannels = peer.AudioCodec == AudioCodec.AacEld ? 2 : Math.Min(settings.AudioChannels, peer.AudioMaximumChannels);
        }
        bool wanted = audioAvailable && settings.SendAudio && interactive && DesktopAvailable() &&
            requestedProcess is not null && peers.Any(peer => peer.AudioCodec is not null);
        if (!wanted) { StopAudio(); return; }
        string? endpoint = requestedProcess == 0 ? audioEndpoint : null;
        var inputLayout = AudioPcmLayout.Stereo;
        if (!synthetic && endpoint is not null && peers.Any(peer => peer.AudioCodec == AudioCodec.Pcm16 && peer.AudioChannels > 2))
        {
            if (audioLayoutCache is not { } cached || cached.Id != endpoint || Environment.TickCount64 - cached.At >= 2000)
            {
                try
                {
                    using var device = EndpointAudioCapture.TryOpen(endpoint);
                    audioLayoutCache = (endpoint, Environment.TickCount64, device is null ? AudioPcmLayout.Stereo : EndpointAudioCapture.Layout(device));
                }
                catch (Exception error) when (ViewerAudioPlayback.IsAudioFailure(error))
                { audioLayoutCache = (endpoint, Environment.TickCount64, AudioPcmLayout.Stereo); }
            }
            inputLayout = audioLayoutCache.Value.Layout;
        }
        foreach (var peer in peers.Where(peer => peer.AudioCodec == AudioCodec.Pcm16))
            peer.AudioChannels = AudioPcmLayout.Output(inputLayout, peer.AudioChannels).Channels;
        if (previousRoutes.Any(route => route.Codec != route.Peer.AudioCodec ||
            (route.Peer.AudioCodec is not null && route.Channels != route.Peer.AudioChannels))) audioRoutingVersion++;
        var choices = peers.Where(peer => peer.AudioCodec is not null).Select(peer => (Codec: peer.AudioCodec!, Channels: peer.AudioChannels))
            .Distinct().OrderBy(choice => choice.Codec, StringComparer.Ordinal).ThenBy(choice => choice.Channels).ToArray();
        string requestedConfiguration = $"{requestedProcess}:{endpoint}:{inputLayout.Mask}:{audioRoutingVersion}:" + string.Join(',', choices.Select(choice => $"{choice.Codec}/{choice.Channels}"));
        if (audioConfiguration != requestedConfiguration) StopAudio();
        if (audioTask is { IsCompleted: false } || DateTimeOffset.UtcNow < retryAudioAt) return;
        audioCancellation?.Dispose();
        audioCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = audioCancellation.Token;
        long current = ++audioGeneration;
        ushort epoch = unchecked(++audioEpoch);
        audioProcessId = requestedProcess;
        audioConfiguration = requestedConfiguration;
        audioError = null;
        audioTask = Task.Run(async () =>
        {
            var encoders = new List<IAudioPacketEncoder>();
            try
            {
                foreach (var choice in choices)
                {
                    void Send(AudioFormat format, AudioPackets packets, double timestamp)
                    {
                        lock (gate)
                            if (current == audioGeneration && !token.IsCancellationRequested && DesktopAvailable())
                                foreach (var peer in peers.Where(peer => peer.AudioCodec == format.Codec && peer.AudioChannels == format.Channels))
                                    peer.Outbox.AddAudio(format, packets, timestamp);
                    }
                    string captureSource = synthetic ? "test" : requestedProcess == 0 ? "desktop" : "app";
                    string? app = window is null ? null : Limit(window.AppName, 64);
                    encoders.Add(choice.Codec == AudioCodec.AacEld ? new AudioPacketEncoder(epoch, captureSource, app, Send, inputLayout) :
                        new PcmAudioPacketEncoder(epoch, choice.Channels, captureSource, app, Send, inputLayout));
                }
                await new HostAudioSource(synthetic, epoch, requestedProcess == 0 ? null : requestedProcess,
                    window is null ? null : Limit(window.AppName, 64)).RunPcmAsync((samples, timestamp) =>
                {
                    foreach (var encoder in encoders) encoder.Push(samples, timestamp);
                }, token, endpoint, inputLayout).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException or
                DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or TimeoutException or InvalidDataException or NAudio.MmException)
            {
                lock (gate)
                    if (current == audioGeneration)
                    {
                        audioError = "Audio capture stopped. Check the selected output device or choose All outputs, and verify the audio codec installation.";
                        retryAudioAt = DateTimeOffset.UtcNow.AddSeconds(3);
                        foreach (var peer in peers) { peer.Outbox.ClearAudio(); SendSettings(peer); }
                    }
            }
            finally { foreach (var encoder in encoders) encoder.Dispose(); }
        });
    }

    private void StopAudio()
    {
        audioGeneration++;
        audioProcessId = null;
        audioConfiguration = null;
        audioCancellation?.Cancel();
        foreach (var peer in peers) peer.Outbox.ClearAudio();
    }

    private void UpdateVideo()
    {
        var requested = RequestedCapture();
        // Keep the encoder alive during a drag. A source, color, frame rate or codec
        // change still takes effect immediately, even if the window is moving.
        if (configuration is { Target.Kind: CaptureTargetKind.Window } current &&
            requested is { } resized && current.Target == resized.Target &&
            resizeDue > Environment.TickCount64 && current.Profile with
            { Width = resized.Profile.Width, Height = resized.Profile.Height } == resized.Profile)
            return;
        if (requested != configuration)
            StopVideo();
        if (requested is null || videoTask is { IsCompleted: false } || DateTimeOffset.UtcNow < retryVideoAt)
            return;
        videoCancellation?.Dispose();
        videoCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        configuration = requested;
        videoError = null;
        long currentGeneration = generation;
        var token = videoCancellation.Token;
        var encoder = generatedVideoFrame is { } frameFixture
            ? new FfmpegVideoSource(ffmpeg, requested.Target, requested.Profile, frameFixture(requested.Profile))
            : new FfmpegVideoSource(ffmpeg, requested.Target, requested.Profile, hardwareEncoding && (!synthetic || fixtureWindow is not null));
        video = encoder;
        videoTask = Task.Run(async () =>
        {
            await using var disposableEncoder = encoder;
            try
            {
                await encoder.RunAsync((frame, _) =>
                {
                    lock (gate)
                        if (generation == currentGeneration && !token.IsCancellationRequested)
                        {
                            if (runningEncoder != encoder.ActiveEncoder)
                            {
                                runningEncoder = encoder.ActiveEncoder;
                                foreach (var peer in peers) SendSettings(peer);
                            }
                            foreach (var peer in peers)
                                peer.Outbox.AddFrame(frame);
                        }
                    return ValueTask.CompletedTask;
                }, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                lock (gate)
                    if (generation == currentGeneration)
                    {
                        bool hdrFallback = requested.Profile.DynamicRange == VideoDynamicRange.Hlg;
                        bool av1Fallback = requested.Profile.Codec == VideoCodec.Av1;
                        bool advancedFallback = requested.Profile.BitDepth == 10 || requested.Profile.Chroma444;
                        if (hdrFallback) hdrFailed = true;
                        else if (av1Fallback) av1Failed = true;
                        else if (advancedFallback) advancedVideoFailed = true;
                        videoError = hdrFallback ? "HDR capture is unavailable. Continuing in SDR."
                            : av1Fallback ? "AV1 encoding is unavailable. Continuing with HEVC."
                            : advancedFallback ? "The requested color format is unavailable. Continuing with 8-bit 4:2:0 video."
                            : "Video capture stopped. Check the selected source and FFmpeg installation.";
                        retryVideoAt = DateTimeOffset.UtcNow.AddSeconds(hdrFallback || av1Fallback || advancedFallback ? 0 : 3);
                        StopVideo();
                    }
            }
        });
        foreach (var peer in peers)
            SendSettings(peer);
    }

    private CaptureConfiguration? RequestedCapture()
    {
        if (!interactive || source.Kind == SourceKind.None)
            return null;
        if (source.Kind == SourceKind.Window && settings.VirtualDisplay && !stagingUnavailable && !StageReady()) return null;
        if (source.Kind == SourceKind.Desktop && DisplayId == VirtualDesktopStops.Choice &&
            (virtualDesktop.DisplayName is null || !displays.Any(display => display.Id == VirtualDesktopStops.Choice && display.Handle != 0))) return null;
        var window = source.Kind == SourceKind.Window ? windows.FirstOrDefault(window => window.Id == source.Id) : null;
        var display = source.Kind == SourceKind.Desktop ? selectedDisplay : null;
        if (window is { Minimized: true }) return null;
        // Window placement can complete after catalog enumeration and before encoder startup.
        // Re-read the selected window without scanning every app a second time.
        if (window is not null && !synthetic)
        {
            var live = desktop.ResolveWindow(window.Id);
            if (live is null || live.Handle != window.Handle || live.ProcessId != window.ProcessId) return null;
            window = live;
        }
        var bounds = window?.CaptureBounds ?? display?.Bounds ?? Rectangle.Empty;
        if (bounds.Width < 1 || bounds.Height < 1)
            return null;
        var target = fixtureWindow ?? (synthetic ? new CaptureTarget(CaptureTargetKind.Synthetic) : window is not null
            ? new CaptureTarget(CaptureTargetKind.Window, window.Handle, (uint)window.ProcessId)
            : new CaptureTarget(display!.Id == VirtualDesktopStops.Choice ? CaptureTargetKind.VirtualMonitor : CaptureTargetKind.Monitor, display.Handle));
        int maximumSide = settings.CaptureScale == 2 ? 4096 : 1920;
        double scale = Math.Min(1, (double)maximumSide / Math.Max(bounds.Width, bounds.Height));
        int fps = RequestedFrameRate();
        if ((source.Kind == SourceKind.Window ? settings.VirtualDisplay && !stagingUnavailable : DisplayId == VirtualDesktopStops.Choice) &&
            virtualDesktop.DisplayMode is { } displayMode && sessionDisplayMode is { } budget)
        {
            fps = Math.Min(fps, Math.Min(displayMode.Fps, budget.Fps));
            scale = Math.Min(scale, budget.CaptureScale(bounds.Width, bounds.Height));
        }
        int width = Math.Max(64, (int)(bounds.Width * scale) & ~1);
        int height = Math.Max(64, (int)(bounds.Height * scale) & ~1);
        // A newly connected viewer can join before advertising its preferred frame rate.
        if (generatedVideoFrame is not null) fps = Math.Min(fps, FfmpegVideoSource.GeneratedFrameMaxFps);
        int bitrate = Math.Max(100_000, (int)((long)settings.Bitrate * fps / 60));
        bool hdr = !hdrFailed && peers.Count == 1 && peers.First().SupportsHlg &&
            (synthetic ? generatedHdrAvailable?.Invoke() == true :
                SourceSupportsHdr(window, display) && GraphicsCaptureWorker.IsSupported);
        var negotiated = NegotiatedVideo.Select(settings, peers.Select(peer => peer.VideoCapabilities), hdr,
            !av1Failed, Formats, advancedVideoFailed);
        return new(target, new(width, height, fps, bitrate,
            DynamicRange: hdr ? VideoDynamicRange.Hlg : VideoDynamicRange.Sdr,
            PrioritizeSpeed: settings.PrioritizeSpeed, Codec: negotiated.Codec,
            BitDepth: negotiated.BitDepth, Chroma444: negotiated.Chroma444), bounds.Size);
    }

    private int RequestedFrameRate() => Math.Min(settings.MaxFPS,
        peers.Count == 0 ? 60 : peers.Max(peer => Math.Clamp(peer.Viewport?.Fps ?? 60, 1, 120)));

    private bool SourceSupportsHdr(DesktopWindow? window, DesktopDisplay? display)
    {
        nint monitor = display?.Handle ?? (window is null ? 0 : Native.MonitorFromWindow(window.Handle, 2));
        long now = Environment.TickCount64;
        if (monitor != hdrMonitor || now >= nextHdrDisplayCheck)
        {
            hdrMonitor = monitor;
            hdrDisplayActive = monitor != 0 && Viewer.HdrViewerSurface.GetMonitorInfo(monitor).Enabled;
            nextHdrDisplayCheck = now + 2000;
        }
        return hdrDisplayActive;
    }

    private void StopVideo()
    {
        if (configuration is null && video is null)
            return;
        generation++;
        runningEncoder = "";
        configuration = null;
        video = null;
        videoCancellation?.Cancel();
        if (videoTask is { IsCompleted: false } retiring)
            _ = retiring.ContinueWith(_ =>
            {
                lock (gate)
                    if (!lifetime.IsCancellationRequested && peers.Count != 0 && videoTask == retiring)
                        RequestRefresh();
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        foreach (var peer in peers)
        {
            peer.Outbox.ClearFrame();
            SendSettings(peer);
        }
    }

    private void RequestKeyframe(Peer peer)
    {
        long now = Environment.TickCount64;
        if (video is null || now - peer.LastKeyframeRequest < 1000)
            return;
        peer.LastKeyframeRequest = now;
        if (now - lastKeyframeRequest < 1000)
            return;
        lastKeyframeRequest = now;
        video.RequestKeyframe();
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync().ConfigureAwait(false);
        lock (gate)
        {
            if (savePointerAt != 0) SavePreferences();
            CancelPendingLaunch();
            desktopApps.Restore();
            windowSize.RestoreAfterSharing();
            ReleaseInput();
            pen?.Dispose();
            pen = null;
            StopVideo();
            StopAudio();
        }
        try
        {
            await Task.WhenAll(maintenance ?? Task.CompletedTask, pointerTask ?? Task.CompletedTask, imagesTask ?? Task.CompletedTask,
                cursorImageTask ?? Task.CompletedTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        try
        {
            if (videoTask is not null) await videoTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        videoCancellation?.Dispose();
        if (audioTask is not null) await audioTask.ConfigureAwait(false);
        audioCancellation?.Dispose();
        lifetime.Dispose();
        try
        {
            await virtualDesktop.DisposeAsync();
            // A physical window can still have an unacknowledged placement when
            // the service stops immediately after its last viewer disconnects.
            for (int attempt = 0; attempt < 4; attempt++)
            {
                lock (gate) { if (desktopApps.Restore() & windowSize.RestoreAfterSharing()) break; }
                if (attempt < 3) await Task.Delay(50).ConfigureAwait(false);
            }
        }
        finally { lock (gate) { desktopApps.Release(); windowSize.Release(); } }
    }

    private sealed record CaptureConfiguration(CaptureTarget Target, VideoProfile Profile, Size SourceSize);

    internal sealed record HostInputFixture(IInputSink Pointer, Func<IRemotePenSink> OpenPen,
        ISyntheticPointerApi? Touch = null);

    private sealed class Peer(CancellationTokenSource connection, Func<InputTarget?> input, HostInputFixture? fixture) : IDisposable
    {
        internal bool Cancelled => connection.IsCancellationRequested;
        internal SessionOutbox Outbox { get; } = new();
        internal bool SupportsHlg { get; init; }
        internal VideoPeerCapabilities? VideoCapabilities { get; init; }
        internal RemoteInput Input { get; } = fixture is null ? new(input) : new(input, fixture.Pointer, fixture.Touch);
        internal Viewport? Viewport { get; set; }
        internal string? AudioCodec { get; set; }
        internal string[]? AudioOffers { get; init; }
        internal int AudioMaximumChannels { get; init; } = 2;
        internal int AudioChannels { get; set; } = 2;
        internal bool Clipboard { get; set; }
        internal bool ClipboardImages { get; set; }
        internal bool RemoteRoute { get; init; }
        internal bool Paired { get; init; } = true;
        internal bool SuppressClipboardReceipt { get; set; }
        internal bool MenuSubscribed { get; set; }
        internal int? MenuVersion { get; set; }
        internal bool PointerKnown { get; set; }
        internal bool TakesFiles { get; init; }
        internal FileTransferReceiver? FileReceiver { get; set; }
        internal FileTransferSender? FileSender { get; set; }
        internal CancellationTokenSource? PickCancellation { get; set; }
        internal long LastPick { get; set; } = -5000;
        internal long FileGeneration;
        internal TransferPoint? FileDrop { get; set; }
        internal uint? FileDropWindow { get; set; }
        internal bool Recording { get; set; }
        internal string DeviceName { get; set; } = "Device";
        internal string? PairedName { get; init; }
        internal bool RecordingLogged { get; set; }
        internal int RecordingChanges { get; set; }
        internal long? LastRecordingEvent { get; set; }
        internal long LastKeyframeRequest { get; set; } = -1000;
        internal long InputSeen;
        private readonly Queue<long> clipboardWrites = new();

        internal bool CanWriteClipboard()
        {
            long now = Environment.TickCount64;
            while (clipboardWrites.TryPeek(out var first) && now - first >= 1000) clipboardWrites.Dequeue();
            if (clipboardWrites.Count >= 4) return false;
            clipboardWrites.Enqueue(now);
            return true;
        }

        internal void Send(MessageKind kind, byte[] payload, bool containsDesktopData = false)
        {
            if (!Cancelled && !Outbox.Add(kind, payload, containsDesktopData))
                _ = connection.CancelAsync();
        }

        public void Dispose() { Input.Dispose(); Outbox.Dispose(); }
    }
}
