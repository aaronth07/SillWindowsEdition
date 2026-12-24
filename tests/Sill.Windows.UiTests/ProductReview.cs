using System.Threading.Channels;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Viewer;

namespace Sill.Windows.UiTests;

public sealed partial class TestApplication
{
    internal static bool ProductReview, FocusedReview;

    // Opt-in composition review uses just the owned test window. Repository captures
    // use the same view with a neutral background and no desktop or account data.
    private static async Task ReviewProductAsync(string output, string state)
    {
        Directory.CreateDirectory(output);
        using var identity = HostIdentity.CreateEphemeral();
        string pins = Path.Combine(state, "hosts.dpapi");
        SecretFile.Write(pins, Wire.Encode(new[] { new SavedHost("studio.example.invalid", 7455, new byte[32], Name: "Studio Mac") }));
        new ViewerPreferences(MuteAudio: true, Media: new(Renderer: 1)).Save(Path.Combine(state, "preferences.dpapi"));
        var appearance = new AppPreferencesStore(state);
        if (!FocusedReview) appearance.Update(new(Material: WindowMaterial.Solid));
        var viewer = new ViewerWindow(new ViewerClient(identity, pins, ""), false, state,
            openHostSettings: () => { }, pairDevice: () => { }, appPreferences: appearance);
        var root = (Grid)viewer.Content;
        var queue = Channel.CreateUnbounded<WireMessage>();
        using var session = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        nint handle = WinRT.Interop.WindowNative.GetWindowHandle(viewer);
        string FileName(string name) => Path.Combine(output, name + ".png");
        T Field<T>(string name) => GetPrivateField<T>(viewer, name);
        try
        {
            root.RequestedTheme = ElementTheme.Dark;
            if (FocusedReview)
            {
                var work = DisplayArea.GetFromWindowId(viewer.AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
                int w = Math.Min(1120, work.Width - 24), h = Math.Min(830, work.Height - 24);
                viewer.AppWindow.MoveAndResize(new(work.X + (work.Width - w) / 2, work.Y + (work.Height - h) / 2, w, h));
                viewer.Activate();
                await UntilAsync(() => root.IsLoaded && handle == NativeHdrGetForegroundWindow(), "active Sill review window");
                await CaptureReviewFramesAsync(handle, (uint)Environment.ProcessId, session.Token, capture => RunAsync(capture));
            }
            else await RunAsync(null);
        }
        finally
        {
            await session.CancelAsync();
            SetPrivateField(viewer, "outbound", null);
            SetPrivateField(viewer, "session", null);
            viewer.Close();
        }

        async Task RunAsync(Func<string, System.Drawing.Rectangle?, Task>? capture)
        {
            async Task Snap(string name, int width = 1024, int height = 750, int delay = 270)
            {
                if (capture is null)
                {
                    await RenderWithThemeBackgroundAsync(root, width, height, FileName(name));
                    if (name is "computers" or "viewer" or "seamless" or "seamless-hover")
                        await RenderOnDesktopAsync(root, width, height, FileName(name + "-desktop"));
                    return;
                }
                await Task.Delay(delay, session.Token);
                if (NativeHdrGetForegroundWindow() != handle)
                    throw new InvalidOperationException("The fixture lost focus. Ending the focused review.");
                await capture(FileName(name), null);
                if (NativeHdrGetForegroundWindow() != handle) throw new InvalidOperationException("Focus changed during capture.");
                Console.WriteLine($"Focused {name} {root.ActualWidth:F0}x{root.ActualHeight:F0}, {viewer.SystemBackdrop?.GetType().Name}, " +
                    $"{Desktop.Native.WindowRefreshRate(handle)} Hz.");
            }
            async Task Open(string button, string name)
            {
                InvokeButton(Field<Button>(button));
                FlyoutPresenter? Popup() => VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)
                    .Select(popup => popup.Child).OfType<FlyoutPresenter>().FirstOrDefault();
                await UntilAsync(() => Popup() is not null, name);
                await Task.Delay(300);
                await RenderPresentedAsync(Popup()!, FileName(name));
                if (capture is not null) await Snap(name + "-open", delay: 20);
                InvokePrivate(viewer, "HideViewerFlyouts");
                await Task.Delay(170);
            }
            Field<ViewerHostPicker>("hostPicker").StartDiscovery();
            await Snap("computers", 900, 630, 540);
            if (capture is not null)
            {
                root.RequestedTheme = ElementTheme.Light;
                await Snap("computers-light");
                appearance.Update(appearance.Current with { Material = WindowMaterial.ThinAcrylic });
                await Snap("computers-acrylic");
                root.RequestedTheme = ElementTheme.Dark;
                appearance.Update(new());
            }
            InvokePrivate(viewer, "ShowAppSettings");
            await Snap("preferences");
            InvokePrivate(viewer, "CloseAppSettings");
            Field<TextBox>("address").Text = "studio.example.invalid";
            SetPrivateField(viewer, "session", session);
            SetPrivateField(viewer, "outbound", queue);
            InvokePrivate(viewer, "BeginHdrSession");
            SetPrivateField(viewer, "hdrCapability", ViewerHdrCapability.Requested);
            var apps = new RemoteWindow[]
            {
                // Standard Sill reports logical points, with a separate Retina video size.
                new(1, "Harbor walk", "Notebook", "org.example.notebook", SampleDocument.Width / 2, SampleDocument.Height / 2),
                new(2, "Ferry times", "Notebook", "org.example.notebook", SampleDocument.Width, SampleDocument.Height),
                new(3, "The inlet", "Gallery", "org.example.gallery", SampleDocument.Width, SampleDocument.Height)
            };
            RemoteCatalog Sample(uint id) => Catalog(new(id == 0 ? SourceKind.None : SourceKind.Window, id), apps)
                with { MacName = "Studio Mac", HostPlatform = "macos", Gestures = 1, Clipboard = 2 };
            void Display(uint id)
            {
                ApplyCatalog(viewer, Sample(id));
                if (id == 0) return;
                var frame = SampleDocument.Frame((int)id - 1);
                frame.EncodedPicture = new(SampleDocument.Width, SampleDocument.Height, 8, false);
                InvokePrivate(viewer, "ReceiveVideoFrame", frame);
                InvokePrivate(viewer, "PresentLatestFrame");
                RequireResize(Field<int>("imageWidth") == SampleDocument.Width, "The fixture picture must reach the viewer.");
            }
            Display(0);
            var callbacks = viewer.CreateCallbacks();
            callbacks.Apps!([new("Gallery", "org.example.gallery"), new("Notebook", "org.example.notebook"), new("Calendar", "org.example.calendar")]);
            callbacks.Settings!(new(new(120, 25_000_000, 1, false, true, SendAudio: true, VirtualDesktop: false),
                false, true, false, new(SampleDocument.Width, SampleDocument.Height, 60, 25, true), SessionPaired: true));
            foreach (var app in apps)
                callbacks.Thumbnail!(new(app.Id.ToString(), SampleDocument.Thumbnail((int)app.Id - 1)));
            await Snap("sources");
            RequireResize(Field<Button>("openFirstApp") is { Visibility: Visibility.Visible, Flyout: not null },
                "The connected viewer needs a direct way to open an app.");
            InvokeButton(Field<Button>("viewDesktop"));
            RequireResize(Field<StackPanel>("sourceActions").Visibility == Visibility.Collapsed,
                "The initial actions must disappear while switching.");
            ApplyCatalog(viewer, Catalog(new(SourceKind.Desktop), apps));
            Display(1);
            await Snap("viewer");
            if (capture is not null) CheckNativeDwmBorderAttribute(viewer, immersive: false);
            await Open("settingsButton", "client-settings");
            await Open("appsButton", "apps");
            var sources = Field<ComboBox>("sources");
            sources.IsDropDownOpen = true;
            try
            {
                await ReviewWindowListAsync(sources, FileName("switcher"));
            }
            finally { sources.IsDropDownOpen = false; }
            await Task.Delay(120);
            viewer.ToggleSeamlessMode();
            if (capture is not null)
            {
                int w = Math.Min(viewer.AppWindow.Size.Width, 1000);
                viewer.AppWindow.Resize(new(w, (int)(w * .625)));
            }
            await Snap("seamless", 1008, 630, 440);
            var toolbar = Field<ViewerWindow.TitlebarBand>("titlebarBand");
            RequireResize(toolbar.ClearAt(new(320d / 840, 23d / 525)) &&
                !toolbar.ClearAt(new(723d / 840, 23d / 525)) && !toolbar.ClearAt(new(39d / 840, 23d / 525)),
                "The sample Mac toolbar must allow a local drag without taking the search or window buttons.");
            if (capture is not null) CheckNativeDwmBorderAttribute(viewer, immersive: true);
            viewer.RevealFloatingTouchControls();
            if (capture is not null)
                for (int i = 0; i < 5; i++) await Snap($"hover-{i}", delay: 20);
            await Snap("seamless-hover", 1008, 630);
            await Open("seamlessMenuButton", "seamless-menu");
            var style = Field<RadioButtons>("seamlessHeaderStyle");
            var panel = Field<ScrollViewer>("pictureScroll");
            double withoutStrip = panel.ActualWidth / panel.ActualHeight;
            foreach (int index in new[] { 1, 2, 3 })
            {
                style.SelectedIndex = index;
                if (index == 1)
                    RequireResize(Field<Border>("seamlessTitleStrip").Background is SolidColorBrush { Color.R: > 230 },
                        "Match app needs to work before a stationary source sends another picture.");
                viewer.RevealSeamlessCommands();
                await Snap($"strip-{index}", 1008, 660);
                if (capture is not null)
                    RequireResize(Math.Abs(panel.ActualWidth / panel.ActualHeight - withoutStrip) < .008,
                        "Showing a title strip cropped the picture.");
            }
            Display(0);
            await Snap("interrupted", 1008, 660);
            RequireResize(IsSeamless(viewer), "An interruption must keep the app frame.");
            Display(2);
            await Snap("resumed", 1008, 660);
            viewer.ToggleSeamlessMode();
            ApplyCatalog(viewer, Sample(0) with { Locked = true, Windows = [], Clipboard = null });
            await Snap("locked");
            if (capture is not null) CheckNativeDwmBorderAttribute(viewer, immersive: false);
            RequireResize(Field<int>("imageWidth") == 0 && Field<StackPanel>("sourceActions").Visibility == Visibility.Collapsed,
                "The locked session must have no picture or launcher.");
            Console.WriteLine("PASS sample document, viewer menus, seamless controls, interruption, restore and lock.");
        }
    }

    private static async Task ReviewWindowListAsync(ComboBox picker, string path)
    {
        await UntilAsync(() => picker.ContainerFromIndex(1) is ComboBoxItem { ActualWidth: > 0 }, "window list menu");
        // The dropdown has its own popup surface. Render its viewport, not the outer canvas.
        for (var current = picker.ContainerFromIndex(1); current is FrameworkElement node; current = VisualTreeHelper.GetParent(node))
        {
            if (node is not ScrollViewer) continue;
            var viewport = VisualTreeHelper.GetParent(node) as Border;
            await RenderPresentedAsync(viewport is null ? node : viewport, path);
            return;
        }
        throw new InvalidOperationException("The open window list has no viewport.");
    }
}
