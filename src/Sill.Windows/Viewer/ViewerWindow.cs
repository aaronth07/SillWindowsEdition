using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Sill.Windows.Protocol;
using Windows.Devices.Input;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace Sill.Windows.Viewer;

internal sealed partial class ViewerWindow : Window
{
    private readonly ViewerClient client;
    private readonly Action? openHostSettings;
    private readonly Action? pairDevice;
    private readonly Func<string?>? localServiceName;
    private readonly TextBox address = new() { Header = "Host address", PlaceholderText = "Address or hostname", MinWidth = 180 };
    private readonly NumberBox port = new() { Header = "Port", Width = 100, Minimum = 1, Maximum = 65535, Value = 7455, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
    private readonly PasswordBox code = new() { Header = "Pairing code (if required)", HorizontalAlignment = HorizontalAlignment.Left,
        MinWidth = 220, MaxLength = 23, PlaceholderText = "12-digit code" };
    private readonly Button connect = new() { Content = "Connect", VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Button endSession = new() { Content = "Disconnect", VerticalAlignment = VerticalAlignment.Bottom };
    private readonly InfoBar connectionError = new() { Severity = InfoBarSeverity.Error, IsClosable = true, Title = "Connection problem" };
    private readonly TextBlock connectionHint = new() { TextWrapping = TextWrapping.Wrap };
    private string? goodbyeMessage;
    private string? pictureError;
    private readonly Button forget = new() { Content = "Forget pairing", VerticalAlignment = VerticalAlignment.Bottom };
    private readonly ComboBox sources = new() { IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center,
        MinWidth = 96, SelectionChangedTrigger = ComboBoxSelectionChangedTrigger.Committed };
    private IReadOnlyList<SourceRow> sourceRows = [];
    private (SourceChoice Target, long Deadline)? sourceRequest;
    private readonly TextBlock status = new() { Text = "", TextWrapping = TextWrapping.Wrap };
    private readonly Image picture = new() { Stretch = Stretch.Uniform, IsHitTestVisible = false };
    private readonly TextBlock emptyTitle = new() { Text = "Connect to a host", FontSize = 24, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock emptyDetail = new() { Text = "Your remote picture will appear here.", FontSize = 14, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel empty = new() { Spacing = 8, MaxWidth = 390, Margin = new Thickness(24), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
    private readonly RemoteViewport stage = new() { IsTabStop = true, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly ViewerKeyboard keyboard = new();
    private readonly HashSet<string> heldButtons = [];
    private CancellationTokenSource? session;
    private Channel<WireMessage>? outbound;
    private Task? activeSession;
    private ViewerVideoFrame? latestFrame;
    private WriteableBitmap? decodedBitmap;
    private long decodedFrames, presentedFrames;
    private long diagnosticsClock = Stopwatch.GetTimestamp(), lastPresentedFrames;
    private double presentationFps, decodingFps;
    private long lastDecodedFrames;
    private string videoDecodeMode = "";
    private VideoPictureInfo? encodedPicture;

    private void ReceiveVideoFrame(ViewerVideoFrame frame)
    {
        Interlocked.Increment(ref decodedFrames);
        if (Interlocked.Exchange(ref latestFrame, frame) is { } previous)
        {
            previous.Dispose();
        }
    }

    private void ReceiveCatalog(RemoteCatalog catalog)
    {
        previewRevocation.Observe(catalog);
        Interlocked.Exchange(ref latestCatalog, catalog);
        ClipboardHostStateChanged(catalog);
    }
    private int pictureResetPending;
    private RemoteCatalog? latestCatalog;
    private bool updatingSources, locked, presenting, closing, allowClose, windowClosed;
    private long nextMove, presentationGeneration;
    private int imageWidth, imageHeight;
    private Point lastPointer;
    private char highSurrogate;

    internal ViewerWindow(ViewerClient client, bool discoveryEnabled = true, string? stateDirectory = null, Action? openHostSettings = null, Func<string?>? localServiceName = null, Action? pairDevice = null, AppPreferencesStore? appPreferences = null)
    {
        this.client = client;
        this.openHostSettings = openHostSettings;
        this.pairDevice = pairDevice;
        this.localServiceName = localServiceName;
        this.appPreferences = appPreferences ?? new();
        computerPreviews = new(stateDirectory, client.PairedDevices);
        Title = "Sill Viewer for Windows";
        WindowChrome.SetInitialSize(this, 1120, 780);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = 760;
            presenter.PreferredMinimumHeight = 500;
        }
        frameInput = Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        frameInput.EnteredMoveSize += OnEnteredMoveSize;
        frameInput.ExitedMoveSize += OnExitedMoveSize;
        var root = BuildInterface(discoveryEnabled);
        RefreshAppAppearance();
        this.appPreferences.Changed += RefreshAppAppearance;
        autoMacCompatibility = this.appPreferences.Current.AutoMacCompatibility;
        this.appPreferences.Changed += OnCompatibilityPreferenceChanged;
        ConfigureViewerPreferences(stateDirectory);
        AutomationProperties.SetName(address, "Host address");
        AutomationProperties.SetName(port, "Sill port");
        AutomationProperties.SetName(code, "Pairing code");
        AutomationProperties.SetName(sources, "Stream source");
        connect.Click += (_, _) => activeSession = StartSessionAsync();
        endSession.Click += (_, _) => CancelSession();
        address.TextChanged += (_, _) => EndpointChanged();
        port.ValueChanged += (_, _) => EndpointChanged();
        UpdateConnectionForm();
        forget.Click += (_, _) => ForgetPairing();
        sources.SelectionChanged += (_, _) => SourceChanged();
        sources.DropDownClosed += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (!windowClosed && !sources.IsDropDownOpen && currentCatalog is { } catalog) UpdateCatalog(catalog);
        });
        foreach (var input in new Control[] { address, port, code })
            input.KeyDown += (_, args) => { if (args.Key == VirtualKey.Enter && connect.IsEnabled) { args.Handled = true; activeSession = StartSessionAsync(); } };
        ConfigureInput();
        renderFallback.Tick += (_, _) =>
        {
            if (Environment.TickCount64 - lastRenderAt < 100) return;
            RefreshHdrDisplay();
            PresentLatestFrame();
        };
        root.Loaded += (_, _) =>
        {
            if (observedViewerRoot != root.XamlRoot)
            {
                if (observedViewerRoot is not null) observedViewerRoot.Changed -= OnViewerRootChanged;
                observedViewerRoot = root.XamlRoot;
                viewerRasterScale = observedViewerRoot.RasterizationScale;
                observedViewerRoot.Changed += OnViewerRootChanged;
            }
            UpdateViewerTitleBar();
            AppAppearance.ApplyTypography(root, this.appPreferences.Current);
            if (session is null && hostPicker.Visibility == Visibility.Visible) hostPicker.StartDiscovery();
        };
        stage.SizeChanged += (_, _) => ScheduleViewport();
        AppWindow.Closing += OnClosing;
        AppWindow.Changed += OnViewerWindowChanged;
        bool watchingContrast = TryWatchHighContrast();
        Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated)
            {
                seamlessDragStart = null;
                ClipboardWindowDeactivated();
                ReleaseInput();
                return;
            }
            if (!watchingContrast && nativeCaption.IsLoaded) ApplyCaptionColors();
            if (!isFullScreen && !windowClosed) WindowChrome.ApplyBorder(WindowHandle);
            ClipboardWindowActivated();
            if (catalogReceived) ScheduleViewport();
        };
        Closed += (_, _) =>
        {
            windowClosed = true;
            this.appPreferences.Changed -= RefreshAppAppearance;
            this.appPreferences.Changed -= OnCompatibilityPreferenceChanged;
            AppWindow.Changed -= OnViewerWindowChanged;
            frameInput.EnteredMoveSize -= OnEnteredMoveSize;
            frameInput.ExitedMoveSize -= OnExitedMoveSize;
            if (observedViewerRoot is not null) observedViewerRoot.Changed -= OnViewerRootChanged;
            if (watchingContrast) accessibilitySettings.HighContrastChanged -= OnViewerHighContrastChanged;
            StopViewerRendering();
            viewportTimer.Stop();
            fileReceiptTimer.Stop();
            seamlessChromeTimer.Stop();
            ResetRemoteCursor(clearShape: true);
            stage.DisposeCursor();
            DisposeWindowCornerMasks();
            hostPicker.Dispose();
            StopClipboardService();
            session?.Cancel();
            ClearView();
            hdrSurface?.Dispose();
        };
    }

    private static Brush ThemeBrush(string key) => (Brush)Application.Current.Resources[key];

    private bool TryReadPort(out int number)
    {
        double value = port.Value;
        number = value is >= 1 and <= 65535 && value == Math.Truncate(value) ? (int)value : 0;
        return number > 0;
    }

    private void EndpointChanged()
    {
        if (session is not null || closing || windowClosed) return;
        code.Password = "";
        connectionError.IsOpen = false;
        UpdateConnectionForm();
    }

    private void UpdateConnectionForm()
    {
        if (session is not null || closing || windowClosed) return;
        bool paired = false;
        bool validEndpoint = false;
        if (TryReadPort(out int number) && !string.IsNullOrWhiteSpace(address.Text))
        {
            try { paired = client.IsPaired(address.Text, number); validEndpoint = true; }
            catch (ArgumentException) { }
        }
        var state = ViewerConnectionForm.ForEndpoint(validEndpoint, paired);
        forget.IsEnabled = state.CanForget;
        forget.Visibility = state.CanForget ? Visibility.Visible : Visibility.Collapsed;
        connect.IsEnabled = state.CanConnect;
        connect.Content = state.Action;
        code.Visibility = state.NeedsCode ? Visibility.Visible : Visibility.Collapsed;
        connectionHint.Text = state.Hint;
    }

    private void CancelSession()
    {
        ReleaseInput();
        session?.Cancel();
    }

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (allowClose) return;
        if (closing) { args.Cancel = true; return; }
        ReleaseInput();
        if (activeSession is not { IsCompleted: false } task) { allowClose = true; return; }
        args.Cancel = true;
        closing = true;
        connect.IsEnabled = false;
        status.Text = "Disconnecting...";
        session?.Cancel();
        try { await task; }
        finally
        {
            allowClose = true;
            DispatcherQueue.TryEnqueue(Close);
        }
    }

    private Task StartSessionAsync() => RunSessionAsync(sdrFallback: false);

    private async Task RunSessionAsync(bool sdrFallback, RemoteCatalog? previousCatalog = null)
    {
        if (session is not null || closing || windowClosed) return;
        bool retryInSdr = false;
        using var lifetime = new CancellationTokenSource();
        session = lifetime;
        StartViewerRendering();
        BeginHdrSession();
        hostPicker.StopSearch();
        HideViewerFlyouts();
        connectionError.IsOpen = false;
        goodbyeMessage = null;
        pictureError = null;
        connect.IsEnabled = forget.IsEnabled = address.IsEnabled = port.IsEnabled = code.IsEnabled = false;
        endSession.IsEnabled = true;
        UpdateSessionControls();
        status.Text = sdrFallback ? "HDR decoding failed. Reconnecting in SDR…" : "Connecting…";
        connectionHint.Text = status.Text;
        ShowEmpty("Connecting", "Waiting for the host to open the session.");
        try
        {
            string endpoint = address.Text;
            if (!TryReadPort(out int endpointPort)) throw new ArgumentException("Enter a whole-number port from 1 to 65535.");
            if (!client.IsPaired(endpoint, endpointPort) && !string.IsNullOrWhiteSpace(code.Password))
            {
                status.Text = "Pairing…";
                connectionHint.Text = status.Text;
                string entered = code.Password;
                code.Password = "";
                await Task.Run(() => client.PairAsync(endpoint, endpointPort, entered, lifetime.Token));
            }
            code.Password = "";
            previewDevice = client.PairedDevice(endpoint, endpointPort);
            var queue = Channel.CreateBounded<WireMessage>(new BoundedChannelOptions(64) { SingleReader = true });
            outbound = queue;
            await using var exchange = new ViewerFileSession(Files.FileDestination.Downloads(), queue.Writer.WriteAsync,
                ConfirmFilesAsync, paths => DispatcherQueue.TryEnqueue(() =>
                {
                    if (!ReferenceEquals(session, lifetime) || lifetime.IsCancellationRequested) return;
                    receivedPaths = paths;
                    receiveStatus.Text = "";
                    ShowFileStatus($"Received {CountFiles(paths.Count)} in Downloads / Sill.");
                }), lifetime.Token, (bytes, total) =>
                {
                    long now = Environment.TickCount64;
                    if (now < Interlocked.Read(ref nextFileProgress) || total == 0) return;
                    Interlocked.Exchange(ref nextFileProgress, now + 250);
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (fileOperation && ReferenceEquals(session, lifetime) && !lifetime.IsCancellationRequested)
                            ShowFileStatus($"Sending files · {bytes * 100 / total}%");
                    });
                }, (bytes, total) => DispatcherQueue.TryEnqueue(() =>
                {
                    if (!ReferenceEquals(session, lifetime) || lifetime.IsCancellationRequested) return;
                    receiveStatus.Text = total == 0 || bytes == total ? "Verifying files…" : $"Receiving files · {bytes * 100 / total}%";
                    UpdateFileCard();
                }), reason => DispatcherQueue.TryEnqueue(() =>
                {
                    if (!ReferenceEquals(session, lifetime) || lifetime.IsCancellationRequested) return;
                    bool pending = receiveStatus.Text.Length > 0;
                    receiveStatus.Text = "";
                    if (reason == "noRoom") ShowFileStatus("There is too little free space to receive these files.");
                    else if (reason == "cantSave") ShowFileStatus("Windows could not save the files in Downloads / Sill.");
                    else if (pending) ShowFileStatus("File transfer stopped.");
                    else UpdateFileCard();
                }));
            fileSession = exchange;
            EnsureClipboardService();
            bool hdrReady = !sdrFallback && PrepareHdrSurface();
            if (sdrFallback)
            {
                hdrCapability = ViewerHdrCapability.SdrFallback;
                UpdateHdrStatus();
            }
            var media = mediaPreferences;
            var receiveOptions = new VideoReceiveOptions(media.HardwareDecoding, PreferredCodec: media.Codec,
                PreferredBitDepth: media.BitDepth, PreferChroma444: media.Chroma444);
            var recording = new ViewerRecordingSession(client.FfmpegPath,
                () => queue.Writer.TryWrite(ViewerCommands.Keyframe()),
                active => ReportRecording(active, lifetime, queue));
            recordingSession = recording;
            recording.Changed += () => OnRecordingChanged(recording);
            UpdateRecordingControls();
            await Task.Run(() => client.ViewAsync(endpoint, endpointPort, queue.Reader,
                value =>
                {
                    if (previousCatalog is { } previous)
                    {
                        previousCatalog = null;
                        if (value.ResumeAfterReconnect(previous) is { } target)
                            queue.Writer.TryWrite(ViewerCommands.SelectSource(target));
                    }
                    ReceiveCatalog(value);
                },
                ReceiveVideoFrame, lifetime.Token, CreateCallbacks(),
                null, ClearPendingVideo, hdrReady, enabled => DispatcherQueue.TryEnqueue(() =>
                {
                    if (ReferenceEquals(session, lifetime) && !lifetime.IsCancellationRequested)
                        HdrNegotiated(enabled);
                }), playAudio: true, videoOptions: receiveOptions, audioEndpoint: media.AudioEndpoint,
                    highPrecisionSurfaceReady: true, audioCodec: media.AudioCodec, audioChannels: media.AudioChannels, files: exchange,
                    autoDetectMacFeatures: () => Volatile.Read(ref autoMacCompatibility), recording: recording));
            if (pictureError is { } message) ShowConnectionError(message);
            else if (lifetime.IsCancellationRequested) status.Text = "Disconnected.";
            else
            {
                status.Text = "";
                connectionError.Severity = InfoBarSeverity.Informational;
                connectionError.Title = "Session ended";
                connectionError.Message = goodbyeMessage ?? "The host closed the connection.";
                connectionError.IsOpen = true;
            }
        }
        catch (ViewerHdrDecodeException) when (!sdrFallback && !lifetime.IsCancellationRequested && !closing && !windowClosed)
        {
            retryInSdr = true;
            previousCatalog = Volatile.Read(ref latestCatalog) ?? currentCatalog;
        }
        catch (Exception error) when (IsSessionError(error))
        {
            if (pictureError is { } message) ShowConnectionError(message);
            else if (lifetime.IsCancellationRequested) status.Text = "Disconnected.";
            else ShowConnectionError(goodbyeMessage ?? DisplayError(error));
        }
        finally
        {
            ReleaseInput();
            if (recordingSession is { } recording)
            {
                await recording.DisposeAsync();
                UpdateRecordingControls();
                recordingSession = null;
            }
            lock (recordingNoticeLock) { recordingNoticeActive = false; recordingNoticeSent = false; pendingRecordingNotices.Clear(); }
            UpdateRecordingControls();
            StopViewerRendering();
            FinishComputerPreview();
            session = null;
            StopClipboardService();
            outbound?.Writer.TryComplete();
            outbound = null;
            fileSession = null; fileDecision?.TrySetResult(false); fileDecision = null;
            fileReceiptTimer.Stop();
            finderPress = null; receivedPaths = []; fileStatus.Text = receiveStatus.Text = ""; SetFileOperation(false);
            ClearView();
            address.IsEnabled = port.IsEnabled = code.IsEnabled = !closing;
            endSession.IsEnabled = false;
            UpdateConnectionForm();
            retryInSdr &= !lifetime.IsCancellationRequested && !closing && !windowClosed;
            if (!retryInSdr && !closing && !windowClosed)
            {
                if (connectionError.IsOpen)
                {
                    if (connectionError.Severity == InfoBarSeverity.Informational) connect.Content = "Reconnect";
                    if (code.Visibility == Visibility.Visible) code.Focus(FocusState.Programmatic);
                    else connect.Focus(FocusState.Programmatic);
                }
                else ShowComputers(refresh: true);
            }
        }
        // A new transport needs fresh input, file consent and recording state, including a new first Hello.
        if (retryInSdr) await RunSessionAsync(sdrFallback: true, previousCatalog);
    }

    private void ShowConnectionError(string message)
    {
        status.Text = "";
        connectionError.Severity = InfoBarSeverity.Error;
        connectionError.Title = "Connection problem";
        connectionError.Message = message;
        connectionError.IsOpen = true;
    }

    private void ForgetPairing()
    {
        try
        {
            if (!TryReadPort(out int number)) throw new ArgumentException("Enter a whole-number port from 1 to 65535.");
            RemoveComputer(address.Text, number);
            UpdateConnectionForm();
            status.Text = "Pairing removed for this address.";
        }
        catch (Exception error) when (IsSessionError(error)) { status.Text = DisplayError(error); }
    }

    private void SourceChanged()
    {
        // Replacing ItemsSource briefly clears the selection. The complete catalog
        // update applies all dependent controls once the active source is selected.
        if (updatingSources) return;
        if (sources.SelectedItem is SourceRow row)
        {
            RequestSource(row.Source);
        }
        UpdateSessionControls();
    }

    private void RequestSource(SourceChoice target)
    {
        if (outbound is null || locked || currentCatalog is not { } catalog ||
            ((sourceRequest?.Target ?? SourceChoice.Parse(catalog.Active)) == target &&
            !(target.Kind == SourceKind.None && suspendedSeamlessWindow is not null))) return;
        ReleaseInput();
        if (!Queue(MessageKind.SelectSource, Wire.Encode(target.ToWire()), false)) return;
        if (target.Kind == SourceKind.None) ExitSeamlessMode();
        sourceRequest = (target, Environment.TickCount64 + 4000);
        ResetPicture();
        UpdateCatalog(catalog);
        ShowEmpty(target.Kind switch
        {
            SourceKind.None => "Stopping stream",
            SourceKind.Desktop => "Opening desktop",
            _ => "Opening window"
        }, "Waiting for the host.");
    }

    private void UpdateVideoStatistics()
    {
        long now = Stopwatch.GetTimestamp();
        double elapsed = Stopwatch.GetElapsedTime(diagnosticsClock, now).TotalSeconds;
        if (elapsed < .5) return;
        long received = Interlocked.Read(ref decodedFrames);
        decodingFps = (received - lastDecodedFrames) / elapsed;
        presentationFps = (presentedFrames - lastPresentedFrames) / elapsed;
        diagnosticsClock = now; lastPresentedFrames = presentedFrames; lastDecodedFrames = received;
        UpdateDiagnostics();
    }

    private readonly DispatcherTimer renderFallback = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private long lastRenderAt;

    private void StartViewerRendering()
    {
        lastRenderAt = Environment.TickCount64;
        CompositionTarget.Rendering += OnViewerRendering;
        renderFallback.Start();
    }

    private void StopViewerRendering()
    {
        CompositionTarget.Rendering -= OnViewerRendering;
        renderFallback.Stop();
    }

    private void OnViewerRendering(object? sender, object args)
    {
        lastRenderAt = Environment.TickCount64;
        RefreshHdrDisplay();
        PresentLatestFrame();
    }

    private async void PresentLatestFrame()
    {
        if (windowClosed) return;
        ApplyComputerPreviewRevocation();
        if (Interlocked.Exchange(ref latestCatalog, null) is { } catalog) UpdateCatalog(catalog);
        else if (sourceRequest is { } waiting && Environment.TickCount64 >= waiting.Deadline && currentCatalog is { } last)
            UpdateCatalog(last);
        if (Interlocked.Exchange(ref pictureResetPending, 0) != 0)
        {
            ResetPicture(clearPending: false);
            if (!locked && sources.SelectedItem is SourceRow { Source.Kind: not SourceKind.None })
                ShowEmpty("Waiting for the picture", "The host will send the selected source shortly.");
        }
        PumpRemoteCursor();
        UpdateVideoStatistics();
        if (presenting) return;
        // The receiver may publish another catalog and its first frame while the UI
        // applies the previous one. Leave that frame for the matching render pass.
        var pending = Volatile.Read(ref latestFrame);
        if (pending is not null && (Volatile.Read(ref pictureResetPending) != 0 ||
            Volatile.Read(ref latestCatalog) is not null ||
            !ReferenceEquals(Interlocked.CompareExchange(ref latestFrame, null, pending), pending))) return;
        using var frame = pending;
        if (PictureResetIsPending || sourceRequest is not null || sources.SelectedItem is not SourceRow { Source.Kind: not SourceKind.None }) return;
        if (frame is null)
        {
            RetryPendingPicture();
            return;
        }
        long generation = presentationGeneration;
        int previousWidth = imageWidth, previousHeight = imageHeight;
        bool previousHighDepthSdr = receivedHighDepthSdr, previousHdr = hdrPanel.Visibility == Visibility.Visible;
        bool previousToneMapping = softwareToneMapping;
        presenting = true;
        hdrSurface?.Presentation.Clear();
        scaler?.Presentation.Clear();
        awaitingFramePresentation = true;
        try
        {
            receivedHighDepthSdr = frame.Rgb16.HasValue || frame.Sdr10.HasValue;
            bool bitmapOutput = false;
            if (frame.Hlg is { } hlg)
            {
                imageWidth = hlg.Width; imageHeight = hlg.Height;
                if (!TryPresentHdr(frame))
                {
                    if (!await ShowPlanarBitmapAsync(frame, hlg.Width, hlg.Height, generation)) return;
                    bitmapOutput = true;
                }
            }
            else if (frame.Sdr10 is { } sdr)
            {
                imageWidth = sdr.Width; imageHeight = sdr.Height;
                if (!TryPresentHighDepthSdr(frame))
                {
                    ClearHdrPicture();
                    if (!await ShowPlanarBitmapAsync(frame, sdr.Width, sdr.Height, generation)) return;
                    bitmapOutput = true;
                }
            }
            else if (frame.Rgb16 is { } rgb)
            {
                imageWidth = rgb.Width; imageHeight = rgb.Height;
                if (!TryPresentHighDepthSdr(frame))
                {
                    ClearHdrPicture();
                    EnsureBitmap(rgb.Width, rgb.Height);
                    using var pixels = new BitmapBuffer(decodedBitmap!.PixelBuffer, checked(rgb.Width * rgb.Height * 4));
                    rgb.ConvertToBgra(frame.Data, pixels.Bytes, bottomUp: false);
                    bitmapOutput = true;
                }
            }
            else if (frame.Bgra is { } bgra)
            {
                if (hdrPanel.Visibility == Visibility.Visible) ClearHdrPicture();
                EnsureBitmap(bgra.Width, bgra.Height);
                int stride = checked(bgra.Width * 4);
                using var pixels = new BitmapBuffer(decodedBitmap!.PixelBuffer, checked(stride * bgra.Height));
                if (bgra.TopDown) frame.Data.AsSpan(0, stride * bgra.Height).CopyTo(pixels.Bytes);
                else
                    for (int row = 0; row < bgra.Height; row++)
                        frame.Data.AsSpan((bgra.Height - 1 - row) * stride, stride).CopyTo(pixels.Bytes[(row * stride)..]);
                bitmapOutput = true;
                imageWidth = bgra.Width; imageHeight = bgra.Height;
            }
            else throw new InvalidDataException("The decoder returned an unsupported pixel format.");
            softwareToneMapping = frame.Hlg.HasValue && bitmapOutput;
            empty.Visibility = Visibility.Collapsed;
            videoDecodeMode = frame.DecodeMode;
            if (encodedPicture != frame.EncodedPicture)
            {
                encodedPicture = frame.EncodedPicture;
                UpdateViewerStreamStatus();
            }
            if (bitmapOutput && !UsesCustomScaling) ShowDecodedSdr();
            if (previousWidth != imageWidth || previousHeight != imageHeight ||
                previousHighDepthSdr != receivedHighDepthSdr || previousHdr != (hdrPanel.Visibility == Visibility.Visible) ||
                previousToneMapping != softwareToneMapping)
            {
                FitFixedWindow();
                UpdatePictureLayout();
                UpdateDiagnostics();
            }
            ObserveFrameColors(frame);
            if (bitmapOutput) DrawScaledSdr();
            UpdateComputerPreview(frame);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException or IOException)
        {
            if (!windowClosed && generation == presentationGeneration && !locked)
            {
                pictureError = "The remote picture could not be displayed. Reconnect and try again.";
                session?.Cancel();
            }
        }
        finally { presenting = false; }
    }

    private void EnsureBitmap(int width, int height)
    {
        if (decodedBitmap is null || decodedBitmap.PixelWidth != width || decodedBitmap.PixelHeight != height)
            decodedBitmap = new WriteableBitmap(width, height);
    }

    private void UpdateCatalog(RemoteCatalog catalog)
    {
        if (currentCatalog is { } prior &&
            (SourceChoice.Parse(prior.Active) != SourceChoice.Parse(catalog.Active) || prior.DesktopDisplay != catalog.DesktopDisplay))
            viewportSchedule.SourceChanged();
        bool nowLocked = !catalog.AllowsInput;
        bool compatibilityChanged = currentCatalog?.EffectiveMacFeatures != catalog.EffectiveMacFeatures;
        if (currentCatalog?.Pencil != catalog.Pencil) ReleasePenInput();
        currentCatalog = catalog;
        RefreshRecordingNotice(catalog);
        if (catalog.EffectiveMacFeatures is { TitlebarHitTest: false }) titlebarPointer = null;
        if (compatibilityChanged) refreshCompatibilityControls?.Invoke();
        if (nowLocked && !locked) { ReleaseInput(); RestoreRegularView(); if (isFullScreen) ToggleFullScreen(); }
        locked = nowLocked;
        if (nowLocked) computerPreviews.Remove(previewDevice);
        UpdatePrivacyControls(catalog);
        ConfigureClipboardService();
        bool paused = locked && MacCompatibility.IsWindowsCatalog(catalog);
        status.Text = paused ? "Sharing is paused." : catalog.OffConsole == true ? "The sharing account is inactive." :
            locked ? "The host is locked." : $"Connected to {Networking.PairingManager.CleanLabel(catalog.MacName)}";
        var previousRow = sources.SelectedItem as SourceRow;
        var previous = previousRow?.Source ?? default;
        var selected = SourceChoice.Parse(catalog.Active) ?? previous;
        if (sourceRequest is { } request)
        {
            if (locked || request.Target == selected) sourceRequest = null;
            else if (Environment.TickCount64 < request.Deadline) selected = request.Target;
            else
            {
                sourceRequest = null;
                status.Text = "The host kept the previous source. Choose another window or try again.";
            }
        }
        if (selected != previous) ReleaseInput();
        // The receiver flushed the previous source before publishing this catalog.
        // A static source's only keyframe may already be queued for this render pass.
        if (selected != previous || selected.Kind == SourceKind.None || locked)
            ResetPicture(clearPending: locked || selected.Kind == SourceKind.None);
        var rows = new List<SourceRow> { new(selected.Kind == SourceKind.None ? "Windows and desktop" : "Stop viewing", default), new("Desktop", new(SourceKind.Desktop)) };
        if (catalog.Windows is not null)
            rows.AddRange(catalog.Windows.DistinctBy(window => window.Id).Select(window => new SourceRow(WindowPreviewLabels.From(window).SelectorText, new(SourceKind.Window, window.Id))));
        // The host can keep streaming a window while refreshing the switcher list.
        if (!locked && selected.Kind == SourceKind.Window && !rows.Any(row => row.Source == selected))
        {
            string label = previousRow?.Source == selected ? previousRow.Title : "Current window";
            rows.Add(new SourceRow(label, selected));
        }
        updatingSources = true;
        try
        {
            if (locked || !sources.IsDropDownOpen)
            {
                if (!sourceRows.SequenceEqual(rows)) sources.ItemsSource = sourceRows = rows;
                sources.SelectedIndex = rows.FindIndex(row => row.Source == selected);
            }
            sources.IsEnabled = !locked;
        }
        finally { updatingSources = false; }
        UpdateSeamlessSource(previous, selected, catalog);
        if (seamlessFlyoutOpen) RefreshSeamlessSourcePicker();
        UpdateSessionControls();
        UpdateWindowPreviews(catalog);
        if (!locked) ScheduleViewport();
        if (paused) ShowEmpty("Sharing paused", "The picture will return when the PC resumes sharing.");
        else if (catalog.OffConsole == true) ShowEmpty("User switched", "Switch back to the sharing account on the host to resume.");
        else if (locked) ShowEmpty("Host locked", "Unlock the host to continue viewing and controlling it.");
        else if (suspendedSeamlessWindow is not null) ShowEmpty("Waiting for the window", "The picture will return when the host resumes sharing.", paused: true);
        else if (selected.Kind == SourceKind.None) ShowSourcePicker();
        else if (imageWidth == 0) ShowEmpty("Waiting for the picture", "The host will send the selected source shortly.");
    }

    private readonly Button returnFromPause = new() { Content = "Return to viewer", HorizontalAlignment = HorizontalAlignment.Center,
        Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
    private readonly Button openFirstApp = new() { Content = "Open an app", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button viewDesktop = new() { Content = "Show desktop", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly StackPanel sourceActions = new() { Spacing = 8, Orientation = Orientation.Horizontal,
        HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };

    private void ShowSourcePicker()
    {
        ShowEmpty(currentCatalog?.Windows is { Length: > 0 } ? "Choose a window above" : "No windows to share", "");
        sourceActions.Visibility = Visibility.Visible;
        empty.IsHitTestVisible = true;
    }

    private void ShowEmpty(string title, string detail, bool paused = false)
    {
        emptyTitle.Text = title;
        emptyDetail.Text = detail;
        emptyDetail.Visibility = detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        sourceActions.Visibility = Visibility.Collapsed;
        returnFromPause.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
        empty.IsHitTestVisible = paused;
        empty.Visibility = Visibility.Visible;
    }
    private void ClearPendingVideo()
    {
        Interlocked.Exchange(ref latestFrame, null)?.Dispose();
        Interlocked.Exchange(ref pictureResetPending, 1);
    }

    private void ResetPicture(bool clearPending = true)
    {
        titlebarBand = null;
        latestPreview = null;
        nextPreviewAt = 0;
        StopFullScreenTransition();
        ReleasePenInput();
        awaitingFramePresentation = false;
        ClearScaledPicture();
        ResetCaptionSample();
        ResetRemoteCursor();
        foreach (var brush in cornerColors) brush.Color = Microsoft.UI.Colors.Transparent;
        presentationGeneration++;
        if (clearPending) Interlocked.Exchange(ref latestFrame, null)?.Dispose();
        ClearHdrPicture();
        softwareToneMapping = receivedHighDepthSdr = false;
        SetSdrPicture(null);
        decodedBitmap = null;
        videoDecodeMode = "";
        if (encodedPicture.HasValue) { encodedPicture = null; UpdateViewerStreamStatus(); }
        decodingFps = presentationFps = 0;
        diagnosticsClock = Stopwatch.GetTimestamp();
        lastDecodedFrames = Interlocked.Read(ref decodedFrames); lastPresentedFrames = presentedFrames;
        imageWidth = imageHeight = 0;
        UpdateWindowCornerMasks();
        UpdateDiagnostics();
    }
    private void ClearView()
    {
        CancelTouch();
        ResetPicture(); ResetRemoteCursor(clearShape: true); Interlocked.Exchange(ref latestCatalog, null);
        Interlocked.Exchange(ref pictureResetPending, 0);
        sources.ItemsSource = null;
        sourceRows = [];
        sourceRequest = null;
        sources.IsEnabled = false;
        keyboard.Clear(); heldButtons.Clear(); highSurrogate = '\0'; locked = false;
        ResetSessionControls();
        ShowEmpty("No stream", "Choose a host to view its apps and desktop.");
    }

    private void ConfigureInput()
    {
        touchDelay.Tick += (_, _) => BeginTouchDrag();
        stage.PointerEntered += (_, args) => HandlePen(args, PenPhase.Move);
        stage.PointerExited += (_, args) => HandlePen(args, PenPhase.Leave);
        stage.PointerMoved += async (_, args) =>
        {
            if (HandlePen(args, PenPhase.Move) || HandleTouch(args, PenPhase.Move)) return;
            lastPointer = args.GetCurrentPoint(stage).Position;
            if (finderDrag != null) { args.Handled = true; return; }
            if (finderPress is { } press && press.Id == args.Pointer.PointerId)
            {
                var pointer = args.GetCurrentPoint(stage);
                var rootPoint = args.GetCurrentPoint(interfaceRoot).Position;
                bool outside = rootPoint.X < 0 || rootPoint.Y < 0 || rootPoint.X >= interfaceRoot.ActualWidth || rootPoint.Y >= interfaceRoot.ActualHeight;
                bool moved = Math.Abs(lastPointer.X - press.Start.X) >= 4 || Math.Abs(lastPointer.Y - press.Start.Y) >= 4;
                if (!pointer.Properties.IsLeftButtonPressed) finderPress = null;
                else if (moved && (!press.AcrossEdge || outside))
                { args.Handled = true; await BeginWindowsFileDragAsync(pointer); return; }
                else if (!press.AcrossEdge) { args.Handled = true; return; }
            }
            UpdateRemoteCursorPosition();
            var drag = MoveStreamPointer(args.Pointer.PointerId, lastPointer, args.GetCurrentPoint(stage).Properties.IsLeftButtonPressed);
            if (drag != StreamDrag.Remote)
            {
                if (drag is StreamDrag.MoveWindow or StreamDrag.Canceled) stage.ReleasePointerCapture(args.Pointer);
                if (drag == StreamDrag.MoveWindow) ViewerChromeNative.MoveWindowFromPointer(WindowHandle);
                args.Handled = true;
            }
        };
        stage.PointerPressed += (_, args) =>
        {
            stage.Focus(FocusState.Pointer);
            var point = args.GetCurrentPoint(stage); lastPointer = point.Position;
            if (HandlePen(args, PenPhase.Down) || HandleTouch(args, PenPhase.Down)) return;
            if (args.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Pen) ReleasePenInput();
            if (StartFinderPress(args)) { args.Handled = true; return; }
            var action = point.Properties.PointerUpdateKind switch { PointerUpdateKind.LeftButtonPressed => "left", PointerUpdateKind.RightButtonPressed => "right", _ => null };
            if (action is not null && PressStreamPointer(action, lastPointer, args.Pointer.PointerId,
                args.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse, Modifiers(), () => stage.CapturePointer(args.Pointer)))
                args.Handled = true;
        };
        stage.PointerReleased += (_, args) =>
        {
            if (HandlePen(args, PenPhase.Up) || HandleTouch(args, PenPhase.Up)) return;
            if (finderDrag != null) { args.Handled = true; return; }
            if (finderPress is { } press && press.Id == args.Pointer.PointerId)
            {
                finderPress = null;
                if (!press.AcrossEdge) { stage.ReleasePointerCapture(args.Pointer); args.Handled = true; return; }
            }
            var point = args.GetCurrentPoint(stage); lastPointer = point.Position;
            var action = point.Properties.PointerUpdateKind switch { PointerUpdateKind.LeftButtonReleased => "left", PointerUpdateKind.RightButtonReleased => "right", _ => null };
            if (action is not null && ReleaseStreamPointer(action, lastPointer, args.Pointer.PointerId)) args.Handled = true;
            if (heldButtons.Count == 0 && titlebarPress is null) stage.ReleasePointerCapture(args.Pointer);
        };
        stage.PointerCaptureLost += (_, args) => { if (!HandleTouchLost(args) && !HandlePenCaptureLost(args)) ReleaseInput(); };
        stage.PointerCanceled += (_, _) => ReleaseInput();
        stage.PointerWheelChanged += (_, args) =>
        {
            var point = args.GetCurrentPoint(stage);
            if (!CanControl || Position(point.Position, false) is not { } position) return;
            var delta = Math.Clamp(point.Properties.MouseWheelDelta / 1400d, -1, 1) * (reverseScroll.IsOn ? -1 : 1);
            Send(MessageKind.Input, new { scroll = new { x = position.X, y = position.Y, dx = point.Properties.IsHorizontalMouseWheel ? delta : 0, dy = point.Properties.IsHorizontalMouseWheel ? 0 : delta } });
            args.Handled = true;
        };
        stage.CharacterReceived += (_, args) =>
        {
            if (char.IsControl(args.Character) || !CanControl || KeyDown(VirtualKey.Control) || KeyDown(VirtualKey.Menu)) return;
            if (char.IsHighSurrogate(args.Character)) highSurrogate = args.Character;
            else
            {
                if (!char.IsLowSurrogate(args.Character)) Send(MessageKind.Input, new { text = new { _0 = args.Character.ToString() } });
                else if (highSurrogate != 0) Send(MessageKind.Input, new { text = new { _0 = new string([highSurrogate, args.Character]) } });
                highSurrogate = '\0';
            }
            args.Handled = true;
        };
        stage.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == VirtualKey.F6 && KeyDown(VirtualKey.Control)) { ReleaseInput(); address.Focus(FocusState.Keyboard); args.Handled = true; return; }
            if (HidUsage(args.Key, false) is not { } usage || !CanControl) return;
            args.Handled = ProcessHardwareKey(usage, true);
        };
        stage.KeyUp += (_, args) =>
        {
            if (HidUsage(args.Key, true) is { } usage && ProcessHardwareKey(usage, false)) args.Handled = true;
        };
    }

    private void ReleaseInput()
    {
        CancelTouch();
        ReleasePenInput();
        finderPress = null;
        titlebarPress = null;
        selectingTitlebarText = false;
        keyboard.Release(SendKey);
        foreach (var button in heldButtons) Pointer(button + "Up", lastPointer, false, true);
        heldButtons.Clear(); highSurrogate = '\0';
    }
    private bool WindowsHost => currentCatalog is { } host && MacCompatibility.IsWindowsCatalog(host);
    private bool ProcessHardwareKey(ushort usage, bool down) => keyboard.Process(usage, down, Modifiers(), WindowsHost,
        ctrlCommand.IsOn, ctrlWordDelete.IsOn, SendKey);
    private void SendKey(ushort usage, bool down, ulong modifiers) => Send(MessageKind.Input, new { key = new { hidUsage = usage, down, modifiers } });
    private static bool KeyDown(VirtualKey key) => (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;
    private static ulong Modifiers() => (KeyDown(VirtualKey.Shift) ? ViewerKeyboard.Shift : 0) |
        (KeyDown(VirtualKey.Control) ? ViewerKeyboard.Control : 0) | (KeyDown(VirtualKey.Menu) ? ViewerKeyboard.Option : 0);
    private static ushort? HidUsage(VirtualKey key, bool includeLetter)
    {
        if (includeLetter || KeyDown(VirtualKey.Control) || KeyDown(VirtualKey.Menu))
        {
            if (key is >= VirtualKey.A and <= VirtualKey.Z) return (ushort)(4 + (int)key - (int)VirtualKey.A);
            if (key is >= VirtualKey.Number1 and <= VirtualKey.Number9) return (ushort)(30 + (int)key - (int)VirtualKey.Number1);
            if (key == VirtualKey.Number0) return 39;
            if (key == VirtualKey.Space) return 44;
        }
        if (key is VirtualKey.Shift or VirtualKey.LeftShift) return 225;
        if (key == VirtualKey.RightShift) return 229;
        if (key is VirtualKey.Control or VirtualKey.LeftControl) return 224;
        if (key == VirtualKey.RightControl) return 228;
        if (key is VirtualKey.Menu or VirtualKey.LeftMenu) return 226;
        if (key == VirtualKey.RightMenu) return 230;
        if (includeLetter || KeyDown(VirtualKey.Control) || KeyDown(VirtualKey.Menu))
        {
            ushort? punctuation = (int)key switch { 0xba => 51, 0xbb => 46, 0xbc => 54, 0xbd => 45, 0xbe => 55, 0xbf => 56, 0xc0 => 53, 0xdb => 47, 0xdc => 49, 0xdd => 48, 0xde => 52, _ => null };
            if (punctuation is not null) return punctuation;
        }
        if (key is >= VirtualKey.F1 and <= VirtualKey.F12) return (ushort)(58 + (int)key - (int)VirtualKey.F1);
        return key switch { VirtualKey.Enter => 40, VirtualKey.Escape => 41, VirtualKey.Back => 42, VirtualKey.Tab => 43, VirtualKey.Insert => 73, VirtualKey.Home => 74, VirtualKey.PageUp => 75, VirtualKey.Delete => 76, VirtualKey.End => 77, VirtualKey.PageDown => 78, VirtualKey.Right => 79, VirtualKey.Left => 80, VirtualKey.Down => 81, VirtualKey.Up => 82, _ => null };
    }
    private bool Pointer(string action, Point point, bool mayDrop, bool clamp = false) => (CanControl || clamp) && Position(point, clamp) is { } position && Queue(MessageKind.Input, Wire.Encode(new { pointer = new { _0 = action, x = position.X, y = position.Y } }), mayDrop);
    private Point? Position(Point pointer, bool clamp)
    {
        if (locked) return null;
        return ViewerGeometry.MapPointer(pointer, stage.ActualWidth, stage.ActualHeight, imageWidth, imageHeight,
            EffectivePictureSize, stage.XamlRoot?.RasterizationScale ?? 1, clamp, isSeamless);
    }
    private void Send<T>(MessageKind kind, T message) => Queue(kind, Wire.Encode(message), false);
    private bool Queue(MessageKind kind, byte[] message, bool mayDrop, bool manualClipboard = false)
    {
        if (outbound is null || (locked && kind != MessageKind.Clipboard)) return false;
        var value = new WireMessage(kind, 0, false, message) { ManualClipboard = manualClipboard };
        if (TryQueueClipboardOrdered(value, mayDrop) is { } ordered)
        {
            if (!ordered && !mayDrop) session?.Cancel();
            return ordered;
        }
        if (outbound.Writer.TryWrite(value)) return true;
        if (!mayDrop) session?.Cancel();
        return false;
    }
    private static bool IsSessionError(Exception error) => error is ArgumentException or IOException or OperationCanceledException or ObjectDisposedException or AuthenticationException or CryptographicException or UnauthorizedAccessException or System.Net.Sockets.SocketException or System.ComponentModel.Win32Exception;
    private static string DisplayError(Exception error) => error switch
    {
        ArgumentException => error.Message,
        AuthenticationException => "The host's identity could not be verified. Check the saved pairing and the host address.",
        OperationCanceledException => "The host did not respond in time.",
        IOException when error.GetType() == typeof(IOException) => error.Message,
        _ => "Could not connect or save pairing. Check the host and the local settings directory."
    };
    private sealed record SourceRow(string Title, SourceChoice Source)
    {
        public override string ToString() => Title;
    }
}
