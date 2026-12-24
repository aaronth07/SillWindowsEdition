using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI;
using Sill.Windows.Protocol;
using Windows.Storage.Pickers;

namespace Sill.Windows.Viewer;

internal sealed partial class ViewerWindow
{
    private ViewerRecordingSession? recordingSession;
    private readonly ToggleSwitch recordingSound = new() { Header = "Include sound", IsOn = true };
    private readonly Button recordingAction = new() { Content = "Record video" };
    private readonly Button recordingStopOverlay = new() { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(12), Visibility = Visibility.Collapsed, Padding = new Thickness(10, 4, 10, 4), MinHeight = 32 };
    private readonly Button recordingStopStatus = new() { Visibility = Visibility.Collapsed, Padding = new Thickness(8, 4, 8, 4), MinHeight = 32 };
    private readonly TextBlock recordingOverlayTime = new();
    private readonly TextBlock recordingStatusTime = new();
    private readonly Button recordingFolderButton = new() { Content = "Choose folder" };
    private readonly Button recordingOpenFolder = new() { Content = "Open folder", Visibility = Visibility.Collapsed };
    private readonly TextBlock recordingFolderLabel = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock recordingStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly DispatcherTimer recordingTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private string recordingFolder = DefaultRecordingFolder();
    private string? recordingCustomFolder;
    private event Action? recordingPreferencesChanged;
    private string? lastRecordingFolder, lastRecordingResult;
    private readonly object recordingNoticeLock = new();
    private bool recordingNoticeActive, recordingNoticeSent;
    private int recordingNoticeFps, recordingNoticeRtt = -1;
    private readonly Queue<bool> pendingRecordingNotices = new();

    private static string DefaultRecordingFolder()
    {
        string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrWhiteSpace(videos)) videos = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrWhiteSpace(videos)) videos = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(videos)) videos = Path.GetTempPath();
        return Path.Combine(videos, "Sill");
    }

    private void SetRecordingFolder(string? customFolder)
    {
        recordingCustomFolder = customFolder;
        recordingFolder = customFolder ?? DefaultRecordingFolder();
        string name = customFolder is null ? DefaultRecordingFolderLabel(recordingFolder) : Path.GetFileName(Path.TrimEndingDirectorySeparator(customFolder));
        recordingFolderLabel.Text = string.IsNullOrWhiteSpace(name) ? customFolder ?? "Videos / Sill" : name;
        ToolTipService.SetToolTip(recordingFolderLabel, recordingFolder);
    }

    private static string DefaultRecordingFolderLabel(string folder)
    {
        var parent = Path.GetDirectoryName(folder);
        if (string.Equals(parent, Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), StringComparison.OrdinalIgnoreCase)) return "Videos / Sill";
        if (string.Equals(parent, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), StringComparison.OrdinalIgnoreCase)) return "Documents / Sill";
        return "Sill";
    }

    private FrameworkElement BuildRecordingControls()
    {
        var panel = new StackPanel { Spacing = 8 };
        recordingFolderLabel.Style = recordingStatus.Style = (Style)Application.Current.Resources["ViewerSecondaryText"];
        AutomationProperties.SetLiveSetting(recordingStatus, AutomationLiveSetting.Polite);
        SetRecordingFolder(null);
        panel.Children.Add(SettingsControls.SwitchRow(recordingSound, "Save the host’s audio in the recording when the stream includes sound."));
        panel.Children.Add(recordingFolderLabel);
        panel.Children.Add(recordingFolderButton);
        panel.Children.Add(recordingAction);
        panel.Children.Add(recordingStatus);
        panel.Children.Add(recordingOpenFolder);
        recordingAction.Click += async (_, _) =>
        {
            if (recordingSession is not { } current) return;
            if (current.State.IsActive) { await current.StopAsync(); return; }
            if (!CanStartRecording) return;
            try { current.Start(recordingFolder, recordingSound.IsOn); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
            { recordingStatus.Text = $"Could not start recording: {error.Message}"; return; }
            UpdateRecordingControls();
        };
        recordingStopOverlay.Content = RecordingIndicator(recordingOverlayTime);
        recordingStopStatus.Content = RecordingIndicator(recordingStatusTime);
        foreach (var button in new[] { recordingStopOverlay, recordingStopStatus })
        {
            AutomationProperties.SetName(button, "Stop recording");
            ToolTipService.SetToolTip(button, "Stop recording");
            button.Click += async (_, _) => { if (recordingSession is { } current) await current.StopAsync(); };
        }
        UpdateRecordingOverlayAppearance();
        recordingFolderButton.Click += async (_, _) =>
        {
            try
            {
                var picker = new FolderPicker();
                picker.FileTypeFilter.Add("*");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
                var folder = await picker.PickSingleFolderAsync();
                if (folder is not null) { SetRecordingFolder(folder.Path); recordingPreferencesChanged?.Invoke(); }
            }
            catch (Exception error) when (error is System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
            { recordingStatus.Text = "Could not open the folder picker."; }
        };
        recordingOpenFolder.Click += (_, _) =>
        {
            if (lastRecordingFolder is not { } path) return;
            try { Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true }); }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
            { recordingStatus.Text = "Could not open the recording folder."; }
        };
        recordingTimer.Tick += (_, _) => UpdateRecordingControls();
        return SettingsGroup("Recording", panel, headerTemplate: "RecordingSectionHeader");
    }

    private static FrameworkElement RecordingIndicator(TextBlock time)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        panel.Children.Add(new FontIcon { Glyph = "\uE71A", FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
        time.VerticalAlignment = VerticalAlignment.Center;
        panel.Children.Add(time);
        return panel;
    }

    private void UpdateRecordingOverlayAppearance()
    {
        foreach (var button in new[] { recordingStopOverlay, recordingStopStatus })
        {
            if (accessibilitySettings.HighContrast)
            {
                button.ClearValue(Control.BackgroundProperty);
                button.ClearValue(Control.ForegroundProperty);
            }
            else
            {
                button.Background = new SolidColorBrush(ColorHelper.FromArgb(220, 30, 30, 30));
                button.Foreground = new SolidColorBrush(Colors.White);
            }
        }
    }

    private bool CanStartRecording => recordingSession is not null && session is { IsCancellationRequested: false } && outbound is not null &&
        currentCatalog is { Locked: not true, OffConsole: not true } &&
        Volatile.Read(ref latestCatalog) is not { Locked: true } and not { OffConsole: true } &&
        SourceChoice.Parse(currentCatalog.Active) is { Kind: not SourceKind.None };

    private void UpdateRecordingControls()
    {
        var state = recordingSession?.State;
        Volatile.Write(ref recordingNoticeFps, (int)Math.Clamp(Math.Round(presentationFps), 0, int.MaxValue));
        Volatile.Write(ref recordingNoticeRtt, roundTripMilliseconds is { } rtt ? (int)Math.Clamp(Math.Round(rtt), 0, int.MaxValue) : -1);
        bool saving = state?.Phase == ViewerRecordingPhase.Saving;
        bool active = state?.IsActive == true && !saving;
        recordingAction.Content = state?.Phase == ViewerRecordingPhase.Countdown ? "Cancel" : active ? "Stop recording" : "Record video";
        recordingAction.IsEnabled = active || (!saving && CanStartRecording);
        recordingSound.IsEnabled = recordingFolderButton.IsEnabled = !active && !saving;
        bool overlay = isSeamless || isFullScreen || regularControls is not null;
        recordingStopOverlay.Visibility = active && overlay ? Visibility.Visible : Visibility.Collapsed;
        recordingStopStatus.Visibility = active && !overlay ? Visibility.Visible : Visibility.Collapsed;
        string elapsed = state?.Phase == ViewerRecordingPhase.Countdown ? $"{state.CountdownSeconds}..." :
            state?.Phase == ViewerRecordingPhase.WaitingForKeyframe ? "Starting" :
            (state?.Elapsed ?? TimeSpan.Zero).ToString(@"hh\:mm\:ss");
        recordingOverlayTime.Text = recordingStatusTime.Text = elapsed;
        string accessibleAction = state?.Phase == ViewerRecordingPhase.Countdown ? "Cancel recording" : "Stop recording";
        AutomationProperties.SetName(recordingStopOverlay, accessibleAction);
        AutomationProperties.SetName(recordingStopStatus, accessibleAction);
        recordingStatus.Text = state?.Phase switch
        {
            ViewerRecordingPhase.Countdown => $"Recording starts in {state.CountdownSeconds}...",
            ViewerRecordingPhase.WaitingForKeyframe => "Waiting for video...",
            ViewerRecordingPhase.Recording => $"Recording {state.Elapsed:hh\\:mm\\:ss}",
            ViewerRecordingPhase.Saving => "Saving recording...",
            ViewerRecordingPhase.Saved => state.Files.Count == 1 ? "Recording saved." : $"Saved {state.Files.Count} recording files.",
            ViewerRecordingPhase.Failed => state.Detail ?? "Recording failed.",
            _ => lastRecordingResult ?? (CanStartRecording ? "Record the current stream to this PC." :
                currentCatalog is { Locked: true } or { OffConsole: true } || Volatile.Read(ref latestCatalog) is { Locked: true } or { OffConsole: true }
                    ? "Recording is unavailable while the host is locked or paused." : "Connect and choose a source to record.")
        };
        if (!string.IsNullOrWhiteSpace(state?.Detail) && state.Phase != ViewerRecordingPhase.Failed)
            recordingStatus.Text += " " + state.Detail;
        if (state?.Phase is ViewerRecordingPhase.Saved or ViewerRecordingPhase.Failed) lastRecordingResult = recordingStatus.Text;
        else if (active) lastRecordingResult = null;
        if (state?.Phase is ViewerRecordingPhase.Saved or ViewerRecordingPhase.Failed && state.Files.Count > 0)
        {
            lastRecordingFolder = Path.GetDirectoryName(state.Files[0]);
            recordingOpenFolder.Visibility = lastRecordingFolder is null ? Visibility.Collapsed : Visibility.Visible;
        }
        bool pendingNotice = FlushRecordingNotices();
        if (active || pendingNotice) recordingTimer.Start(); else recordingTimer.Stop();
    }

    private void OnRecordingChanged(ViewerRecordingSession owner) => DispatcherQueue.TryEnqueue(() =>
    {
        if (!windowClosed && ReferenceEquals(recordingSession, owner)) UpdateRecordingControls();
    });

    private void ReportRecording(bool active, CancellationTokenSource owner, System.Threading.Channels.Channel<WireMessage> queue)
    {
        lock (recordingNoticeLock)
        {
            if (!ReferenceEquals(owner, session)) return;
            recordingNoticeActive = active;
            var catalog = Volatile.Read(ref latestCatalog) ?? Volatile.Read(ref currentCatalog);
            if (catalog?.Recordings >= 1) EnqueueRecordingNotice(active);
            FlushRecordingNoticesLocked(queue);
        }
        DispatcherQueue.TryEnqueue(UpdateRecordingControls);
    }

    private void EnqueueRecordingNotice(bool active)
    {
        bool last = pendingRecordingNotices.Count > 0 ? pendingRecordingNotices.Last() : recordingNoticeSent;
        if (last != active) pendingRecordingNotices.Enqueue(active);
    }

    private void FlushRecordingNoticesLocked(System.Threading.Channels.Channel<WireMessage> queue)
    {
        while (pendingRecordingNotices.TryPeek(out bool active))
        {
            if (!queue.Writer.TryWrite(ViewerCommands.RecordingNotice(active, Volatile.Read(ref recordingNoticeFps), Volatile.Read(ref recordingNoticeRtt)))) return;
            pendingRecordingNotices.Dequeue();
            recordingNoticeSent = active;
        }
    }

    private bool FlushRecordingNotices()
    {
        lock (recordingNoticeLock)
        {
            if (outbound is { } queue) FlushRecordingNoticesLocked(queue);
            return pendingRecordingNotices.Count > 0;
        }
    }

    private void RefreshRecordingNotice(RemoteCatalog catalog)
    {
        lock (recordingNoticeLock)
        {
            if (catalog.Recordings >= 1 && recordingNoticeActive) EnqueueRecordingNotice(true);
            if (outbound is { } queue) FlushRecordingNoticesLocked(queue);
        }
    }
}

