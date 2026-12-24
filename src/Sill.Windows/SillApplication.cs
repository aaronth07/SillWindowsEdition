using System.Net.Sockets;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Sill.Windows.Desktop;
using Sill.Windows.Host;
using Sill.Windows.Networking;
using Sill.Windows.Viewer;

namespace Sill.Windows;

public sealed partial class SillApplication : Application, IDisposable
{
    private readonly HostOptions options;
    private readonly string setupDiagnostic;
    private readonly string? launchError;
    private readonly bool probeViewer;
    private readonly AppPreferencesStore appPreferences;
    private readonly HashSet<Window> windows = [];
    private string? ffmpeg;
    private HostLifetime? host;
    private ViewerWindow? viewer;
    private HostWindow? hostSettings;
    private EncoderSetupWindow? setupWindow;
    private TrayIcon? tray;
    private DispatcherQueueTimer? trayRefresh;
    private bool quitting, disposed, hostRequested;
    private AppLaunchKind requestedWindow;
    private string? hostFailure;
    private FileStream? viewerLease;
    private HostIdentity? viewerIdentity;

    internal SillApplication(HostOptions options, string? ffmpeg, string setupDiagnostic, string? launchError = null, bool probeViewer = false)
    {
        this.options = options;
        hostRequested = !options.Viewer;
        requestedWindow = options.LaunchKind;
        this.ffmpeg = ffmpeg;
        this.setupDiagnostic = setupDiagnostic;
        this.launchError = launchError;
        this.probeViewer = probeViewer;
        appPreferences = new(probeViewer || launchError is not null || options.Synthetic ? null : options.StateDirectory);
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
        InitializeComponent();
    }

    internal int ExitCode { get; private set; }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // WinUI initializes the application resource dictionaries after construction.
        // The system palette remains usable if a custom accent cannot be read.
        try { AppAppearance.ConfigureAccentResources(Resources); }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            Console.Error.WriteLine("Using the Windows accent colors.");
        }
        if (probeViewer)
        {
            try
            {
                using var identity = HostIdentity.CreateEphemeral();
                var window = new ViewerWindow(new ViewerClient(identity, "", ""), false);
                Console.WriteLine(window.ProbeSeamlessBlur() ? "Seamless backdrop blur available." : "Seamless backdrop tint active.");
                window.Close();
                Console.WriteLine("Viewer construction passed.");
            }
            catch (Exception error) when (Program.IsStartupError(error))
            {
                Console.Error.WriteLine(error);
                ExitCode = 1;
            }
            finally { Exit(); }
            return;
        }
        try
        {
            if (launchError is not null)
            {
                ExitCode = 1;
                ShowError("Sill could not open", new ArgumentException(launchError));
            }
            else if (requestedWindow == AppLaunchKind.Startup && ffmpeg is null)
            {
                hostFailure = "Open Sill to finish video setup.";
                EnsureTray();
                tray?.UpdateStatus(0, hostFailure);
            }
            else if (ffmpeg is not null)
                OpenRequestedWindow();
            else
                OpenSetup();
        }
        catch (Exception exception) when (Program.IsStartupError(exception))
        {
            ExitCode = 1;
            ShowError("Sill could not start", exception);
        }
    }

    private void OpenSetup()
    {
        if (setupWindow is not null) { setupWindow.Activate(); return; }
        var setup = new EncoderSetupWindow(options.StateDirectory, setupDiagnostic);
        setupWindow = setup;
        setup.EncoderSelected += executable =>
        {
            try
            {
                ffmpeg = executable;
                OpenRequestedWindow();
                setup.Close();
            }
            catch (Exception exception) when (Program.IsStartupError(exception))
            {
                setup.ShowError(Program.DescribeStartupError(exception));
            }
        };
        Activate(setup, () => setupWindow = null);
        if (options.Ffmpeg is null) _ = setup.DownloadAsync();
    }

    private void OpenRequestedWindow()
    {
        if (requestedWindow is AppLaunchKind.HostSettings or AppLaunchKind.PairDevice)
        {
            OpenHostSettings(requestedWindow == AppLaunchKind.PairDevice);
            return;
        }
        if (hostRequested)
            EnsureHost();
        if (requestedWindow == AppLaunchKind.Startup) return;
        if (options.Synthetic)
            OpenHostSettings();
        else
            OpenViewer();
    }

    internal void ActivateExisting(AppLaunchKind kind)
    {
        if (quitting || kind == AppLaunchKind.Startup) return;
        if (kind != AppLaunchKind.Viewer) hostRequested = true;
        requestedWindow = kind;
        try
        {
            if (ffmpeg is null) { OpenSetup(); return; }
            OpenRequestedWindow();
        }
        catch (Exception exception) when (Program.IsStartupError(exception))
        {
            ShowError("Sill could not open", exception);
        }
    }

    private bool EnsureHost()
    {
        if (host is not null) return true;
        try
        {
            host = new HostLifetime(options, ffmpeg!);
            var queue = DispatcherQueue.GetForCurrentThread();
            if (!options.Synthetic)
            {
                var owner = host;
                host.Host.PickFiles = async token =>
                {
                    var answer = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (!queue.TryEnqueue(async () =>
                    {
                        if (token.IsCancellationRequested || quitting || owner != host || !owner.Host.ShareFiles)
                        { answer.TrySetResult([]); return; }
                        try
                        {
                            OpenHostSettings();
                            if (hostSettings is null) answer.TrySetResult([]);
                            else answer.TrySetResult(await ViewerWindow.PickLocalFilesAsync(hostSettings.AppWindow.Id,
                                "Send files to paired device", token));
                        }
                        catch (Exception e) when (e is OperationCanceledException or UnauthorizedAccessException or
                            System.Runtime.InteropServices.COMException or ArgumentException or InvalidOperationException)
                        { answer.TrySetResult([]); }
                    })) return [];
                    return await answer.Task.WaitAsync(token);
                };
                host.Host.FilesReceived = (_, _, paths) => queue.TryEnqueue(() =>
                {
                    if (!quitting && owner == host && paths.Count > 0)
                        tray?.ShowNotice("Files received", $"Saved {paths.Count} {(paths.Count == 1 ? "file" : "files")} in Downloads / Sill.");
                });
            }
            long lastNotice = -30_000;
            host.Pairing.PairingRequested += _ => queue.TryEnqueue(() =>
            {
                long now = Environment.TickCount64;
                if (quitting || now - lastNotice < 30_000 || host?.Pairing.CurrentOffer is not null) return;
                lastNotice = now;
                tray?.ShowNotice("A device wants to pair", "Select here to show a pairing code on this PC.",
                    () => OpenHostSettings(pairDevice: true));
            });
            hostFailure = null;
        }
        catch (Exception exception) when (!options.Synthetic && AppLifetimePolicy.IsSharingConflict(exception))
        {
            hostFailure = "Sharing from this PC is unavailable because another Sill version or app is using its settings or port. Viewing remains available. Quit the older host, then retry Host settings.";
        }
        try
        {
            EnsureTray();
            if (host is { } current) current.Host.SetClipboard(current.Host.State.ShareClipboard, tray!.WindowHandle);
            viewer?.SetLocalHostStatus(hostFailure);
            return host is not null;
        }
        catch
        {
            host?.Dispose(); host = null;
            tray?.Dispose(); tray = null;
            throw;
        }
    }

    private void EnsureTray()
    {
        if (tray is not null) return;
        tray = new TrayIcon(ActivateViewerFromHost, () => OpenHostSettings(), () => OpenHostSettings(pairDevice: true), Quit);
        trayRefresh = DispatcherQueue.GetForCurrentThread().CreateTimer();
        trayRefresh.Interval = TimeSpan.FromSeconds(1);
        trayRefresh.Tick += (_, _) =>
        {
            if (host is { } current)
            {
                var state = current.Host.State;
                tray?.UpdateStatus(state.ConnectedDevices, state.VideoError ?? current.DiscoveryError, current.Host.SharingPaused, state.RecordingDevices);
            }
            else tray?.UpdateStatus(0, hostFailure);
        };
        trayRefresh.Start();
    }

    private void OpenHostSettings(bool pairDevice = false)
    {
        if (quitting) return;
        try
        {
            if (ffmpeg is null)
            {
                requestedWindow = pairDevice ? AppLaunchKind.PairDevice : AppLaunchKind.HostSettings;
                OpenSetup();
                return;
            }
            hostRequested = true;
            if (!EnsureHost())
            {
                ShowError(pairDevice ? "Pairing code unavailable" : "Host settings unavailable",
                    new ArgumentException(hostFailure ?? "Sharing could not start on this PC."));
                return;
            }
            if (hostSettings is null)
            {
                var lifetime = host!;
                hostSettings = new HostWindow(lifetime.Host, lifetime.Pairing, lifetime.Server.Port, options.Synthetic,
                    lifetime.Discovery, ActivateViewerFromHost, tray!.WindowHandle,
                    () => (lifetime.DiscoveryActive, lifetime.DiscoveryError), lifetime.RemotePreferences, lifetime.ApplyRemoteAccess, appPreferences,
                    lifetime.PairingRequirement, lifetime.ApplyPairingRequirement);
                Activate(hostSettings, () => hostSettings = null);
            }
            hostSettings.ShowSettings(pairDevice);
        }
        catch (Exception exception) when (Program.IsStartupError(exception))
        {
            ShowError("Sill could not open host settings", exception);
        }
    }

    private void Quit()
    {
        if (quitting) return;
        quitting = true;
        trayRefresh?.Stop();
        hostSettings?.PrepareToQuit();
        foreach (var window in windows.ToArray()) window.Close();
        if (windows.Count == 0) { Dispose(); Exit(); }
    }

    private void ActivateViewerFromHost()
    {
        try
        {
            if (ffmpeg is null) { requestedWindow = AppLaunchKind.Normal; OpenSetup(); }
            else OpenViewer();
        }
        catch (Exception exception) when (Program.IsStartupError(exception))
        {
            ShowError("Sill could not open the viewer", exception);
        }
    }

    private void ShowError(string title, Exception exception)
    {
        string message = Program.DescribeStartupError(exception);
        Console.Error.WriteLine(message);
        var window = new Window { Title = "Sill for Windows Error", SystemBackdrop = new MicaBackdrop() };
        var panel = new StackPanel { Padding = new Thickness(24), Spacing = 18 };
        var error = new InfoBar
        {
            IsOpen = true,
            IsClosable = false,
            Severity = InfoBarSeverity.Error,
            Title = title,
            Message = message
        };
        var close = new Button { Content = "Close", HorizontalAlignment = HorizontalAlignment.Right };
        close.Click += (_, _) => window.Close();
        panel.Children.Add(error);
        panel.Children.Add(close);
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(WindowChrome.CreateTitleBar(window, "Sill for Windows"));
        var scroll = new ScrollViewer { Content = panel };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);
        window.Content = root;
        WindowChrome.SetInitialSize(window, 620, 330);
        Activate(window);
    }

    private void OpenViewer()
    {
        if (viewer is not null)
        {
            viewer.SetLocalHostStatus(hostFailure);
            viewer.RestoreAndActivate();
            return;
        }

        string state = Path.Combine(options.StateDirectory, "viewer");
        try
        {
            viewerLease = Program.OpenStateLease(state);
            viewerIdentity = HostIdentity.LoadOrCreate(state);
            viewer = new ViewerWindow(new ViewerClient(viewerIdentity, Path.Combine(state, "hosts.dpapi"), ffmpeg!), !options.NoDiscovery,
                state, () => OpenHostSettings(), () => host?.Discovery?.InstanceName, () => OpenHostSettings(pairDevice: true), appPreferences);
            viewer.SetLocalHostStatus(hostFailure);
            Activate(viewer, () =>
            {
                ReleaseViewer();
                if (!appPreferences.Current.CloseToTray && !quitting)
                    DispatcherQueue.GetForCurrentThread().TryEnqueue(Quit);
            });
            tray?.ClearNotice();
        }
        catch (IOException exception) when ((exception.HResult & 0xffff) is 32 or 33)
        {
            ReleaseViewer();
            const string message = "Close the earlier Sill viewer, then reopen Sill. Its saved pairing data is already in use. You can also retry Open Sill from the notification icon.";
            if (tray is not null) tray.ShowNotice("Close the earlier Sill viewer", message);
            else throw new ArgumentException(message, exception);
        }
        catch
        {
            ReleaseViewer();
            throw;
        }
    }

    private void Activate(Window window, Action? release = null)
    {
        windows.Add(window);
        window.Closed += (_, _) =>
        {
            windows.Remove(window);
            try { release?.Invoke(); }
            finally
            {
                if (AppLifetimePolicy.ShouldExit(windows.Count, tray is not null, quitting))
                {
                    Dispose();
                    Exit();
                }
            }
        };
        try { window.Activate(); }
        catch { windows.Remove(window); throw; }
    }

    private void ReleaseViewer()
    {
        viewer = null;
        try { viewerIdentity?.Dispose(); }
        finally
        {
            viewerIdentity = null;
            viewerLease?.Dispose();
            viewerLease = null;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        trayRefresh?.Stop();
        try { host?.Dispose(); }
        finally
        {
            host = null;
            tray?.Dispose();
            tray = null;
            ReleaseViewer();
        }
    }

    private sealed class HostLifetime : IDisposable
    {
        private readonly FileStream? lease;
        private readonly HostIdentity? identity;
        internal PairingManager Pairing { get; } = null!;
        internal StreamHost Host { get; } = null!;
        internal LanServer Server { get; } = null!;
        internal RemoteAccessPreferences RemotePreferences { get; } = null!;
        internal PairingRequirementPreferences PairingRequirement { get; } = null!;
        internal MdnsAdvertiser? Discovery { get; }
        internal bool DiscoveryActive { get; private set; }
        internal string? DiscoveryError { get; private set; }
        private Task? discoveryStart;
        private readonly CancellationTokenSource discoveryLifetime = new();
        private bool disposed;

        internal HostLifetime(HostOptions options, string ffmpeg)
        {
            try
            {
                lease = options.Synthetic ? null : Program.OpenStateLease(options.StateDirectory);
                identity = options.Synthetic ? HostIdentity.CreateEphemeral() : HostIdentity.LoadOrCreate(options.StateDirectory);
                Pairing = new PairingManager(identity, options.Synthetic ? null : options.StateDirectory, options.Name)
                {
                    IsHostLocked = () => !options.Synthetic && !DesktopSession.IsAvailable
                };
                RemotePreferences = new(options.Synthetic ? null : options.StateDirectory);
                PairingRequirement = new(options.Synthetic ? null : options.StateDirectory);
                Host = new StreamHost(Pairing.DisplayName, ffmpeg, options.Synthetic,
                    () => identity.CreateSignedHostInfo(Pairing.DisplayName, Server.Port, Server.RemoteSettings), options.Synthetic ? null : options.StateDirectory);
                Server = new LanServer(identity, Pairing, (stream, peer, token) => Host.RunSessionAsync(stream, token, peer.RemoteRoute, peer.Name, peer.Paired));
                Server.SetRequirePairing(PairingRequirement.Required);
                try { Server.StartAsync(options.Port, loopbackOnly: options.Synthetic).GetAwaiter().GetResult(); }
                catch (SocketException exception) when (exception.SocketErrorCode == SocketError.AddressAlreadyInUse)
                {
                    throw new ArgumentException($"TCP port {options.Port} is in use. Close the other app or launch Sill with --port 0.", exception);
                }
                Server.SetRemoteAccess(RemotePreferences.Current);
                Host.Start();
                if (!options.NoDiscovery && !options.Synthetic)
                {
                    Discovery = new MdnsAdvertiser(Pairing.DisplayName, Server.Port, identity.CreateRecognitionTag());
                    Discovery.SetRequirePairing(PairingRequirement.Required);
                    discoveryStart = StartDiscoveryAsync();
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal void ApplyPairingRequirement(bool required)
        {
            if (required) { Server.SetRequirePairing(true); Discovery?.SetRequirePairing(true); PairingRequirement.RequireForSession(); }
            PairingRequirement.Save(required);
            if (!required) { Server.SetRequirePairing(false); Discovery?.SetRequirePairing(false); }
        }

        internal void ApplyRemoteAccess(RemoteAccessSettings settings)
        {
            settings = settings.Validate();
            // Revocation takes effect even if persistence subsequently fails.
            if (!settings.Enabled) Server.SetRemoteAccess(settings);
            else if (Server.RemoteSettings.Internet && !settings.Internet)
                Server.SetRemoteAccess(Server.RemoteSettings with { Enabled = false, Internet = false });
            try
            {
                RemotePreferences.Save(settings);
                Server.SetRemoteAccess(settings);
            }
            finally { Host.RefreshHostInfo(); }
        }

        private async Task StartDiscoveryAsync()
        {
            try { await Discovery!.StartAsync(discoveryLifetime.Token).ConfigureAwait(false); DiscoveryActive = true; }
            catch (OperationCanceledException) when (discoveryLifetime.IsCancellationRequested) { }
            catch (Exception error) when (error is IOException or SocketException or InvalidOperationException or ObjectDisposedException)
            { DiscoveryError = "Network discovery could not start."; }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try
            {
                discoveryLifetime.Cancel();
                discoveryStart?.GetAwaiter().GetResult();
                Discovery?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            finally
            {
                try { Server?.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
                finally
                {
                    try { Host?.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
                    finally
                    {
                        Pairing?.Dispose();
                        identity?.Dispose();
                        lease?.Dispose();
                        discoveryLifetime.Dispose();
                    }
                }
            }
        }
    }
}
