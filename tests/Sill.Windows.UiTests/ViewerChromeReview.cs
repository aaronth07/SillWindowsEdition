using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Sill.Windows.Viewer;

namespace Sill.Windows.UiTests;

public sealed partial class TestApplication
{
    private static async Task CheckSeamlessFocusAsync(ViewerWindow viewer)
    {
        var stage = GetPrivateField<RemoteViewport>(viewer, "stage");
        var commands = GetPrivateField<StackPanel>(viewer, "seamlessWindowCommands");
        var button = commands.Children.OfType<Button>().First();
        SetPrivateField(viewer, "seamlessChromeHovered", false);
        viewer.RevealSeamlessCommands();
        if (!button.Focus(FocusState.Keyboard))
            throw new InvalidOperationException("The caption could not receive keyboard focus.");
        await Task.Delay(650);
        if (!commands.IsHitTestVisible || button.FocusState != FocusState.Keyboard)
            throw new InvalidOperationException("The idle timer hid a keyboard-focused caption control.");

        stage.Focus(FocusState.Programmatic);
        if (!button.Focus(FocusState.Pointer))
            throw new InvalidOperationException("The caption could not receive pointer focus.");
        viewer.RevealSeamlessCommands();
        await UntilAsync(() => !commands.IsHitTestVisible, "pointer-focused caption controls fade after leaving");
        if (button.IsTabStop || stage.FocusState == FocusState.Unfocused)
            throw new InvalidOperationException("The hidden caption kept keyboard input from the stream.");
        Console.WriteLine("PASS immersive controls retain keyboard focus and return pointer focus to the stream after fading.");
    }

    private static async Task CheckAppCursorAsync(ViewerWindow viewer, Grid root, ViewerCallbacks callbacks)
    {
        var stage = GetPrivateField<RemoteViewport>(viewer, "stage");
        var cursor = GetPrivateField<Canvas>(viewer, "cursorLayer");
        // Change the source underneath a stationary local pointer without sending desktop input.
        callbacks.Pointer!(new RemotePointer(.42, .65, true, 0));
        InvokePrivate(viewer, "PumpRemoteCursor");
        await Task.Delay(80);
        SetPrivateField(viewer, "lastPointer", new global::Windows.Foundation.Point(stage.ActualWidth / 2, stage.ActualHeight / 2));
        InvokePrivate(viewer, "UpdateRemoteCursorPositionCore", true);
        if (!stage.UsesTransparentCursor || cursor.Visibility != Visibility.Visible ||
            GetPrivateField<Canvas>(viewer, "cornerFill").Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("App viewing did not show the host cursor and crop source corners without corner fills.");
        InvokePrivate(viewer, "UpdateRemoteCursorPositionCore", false);
        if (stage.UsesTransparentCursor)
            throw new InvalidOperationException("Windows cursor ownership did not return on picture exit.");
        await UntilAsync(() => cursor.Visibility == Visibility.Collapsed, "app cursor fade after stationary exit");
        if (viewer.AppWindow.IsVisible)
            throw new InvalidOperationException("Cursor checks exposed the hidden viewer.");
        Console.WriteLine("PASS app hover shows the host cursor and restores Windows cursor ownership on exit.");
    }

    private static async Task CheckSeamlessMenuAsync(ViewerWindow viewer, Grid root, string output)
    {
        CheckSeamlessClientInput(viewer);
        CheckFloatingInput(viewer);
        var button = GetPrivateField<Button>(viewer, "seamlessMenuButton");
        var flyout = GetPrivateField<Flyout>(viewer, "viewerToolsFlyout");
        var regions = Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(viewer.AppWindow.Id)
            .GetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Passthrough);
        var center = button.TransformToVisual(root).TransformPoint(new(button.ActualWidth / 2, button.ActualHeight / 2));
        double scale = root.XamlRoot.RasterizationScale;
        if (!regions.Any(rect => center.X * scale >= rect.X && center.Y * scale >= rect.Y &&
            center.X * scale < rect.X + rect.Width && center.Y * scale < rect.Y + rect.Height))
            throw new InvalidOperationException("The immersive title menu is outside the native client input region.");
        var previousMode = flyout.ShowMode;
        flyout.ShowMode = FlyoutShowMode.Transient;
        try
        {
            InvokeButton(button);
            await UntilAsync(() => VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot).Any(
                popup => popup.Child is FlyoutPresenter), "immersive title button viewer dropdown");
            var presenters = VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot).Select(popup => popup.Child).ToArray();
            if (presenters.Any(presenter => presenter is MenuFlyoutPresenter) ||
                presenters.OfType<FlyoutPresenter>().All(presenter =>
                    !ReferenceEquals(presenter.Content, flyout.Content)) || viewer.AppWindow.IsVisible)
                throw new InvalidOperationException("The immersive title menu did not open the shared viewer dropdown in its hidden window.");
            if (AutomationProperties.GetName(button) != "Streaming controls")
                throw new InvalidOperationException("The immersive menu lost its accessible label.");
            var presenter = presenters.OfType<FlyoutPresenter>().Single(item => ReferenceEquals(item.Content, flyout.Content));
            if (flyout.Content is ScrollViewer scroll)
            {
                scroll.ChangeView(null, 0, null, true);
                await UntilAsync(() => scroll.VerticalOffset < 1, "viewer dropdown scroll position");
            }
            await Task.Delay(500);
            await RenderPresentedAsync(presenter, Path.Combine(output, "synthetic-seamless-menu.png"));
            var files = GetPrivateField<Button>(viewer, "filesButton");
            var filesVisibility = files.Visibility;
            bool filesEnabled = files.IsEnabled;
            try
            {
                files.Visibility = Visibility.Visible;
                files.IsEnabled = true;
                await Task.Delay(250);
                var section = GetPrivateField<Expander>(viewer, "seamlessCommandsSection");
                var fileShortcut = Children<Button>((DependencyObject)section.Content).Single(item => AutomationProperties.GetName(item) == "Transfer files");
                if (fileShortcut.Visibility != Visibility.Visible || !fileShortcut.IsEnabled)
                    throw new InvalidOperationException("The seamless file shortcut did not follow the available transfer action.");
                await RenderPresentedAsync(presenter, Path.Combine(output, "synthetic-seamless-menu-files.png"));
            }
            finally { files.Visibility = filesVisibility; files.IsEnabled = filesEnabled; }
            var theme = root.RequestedTheme;
            try
            {
                root.RequestedTheme = ElementTheme.Light;
                await Task.Delay(500);
                await RenderPresentedAsync(presenter, Path.Combine(output, "synthetic-seamless-menu-light.png"));
            }
            finally { root.RequestedTheme = theme; }
            flyout.Hide();
            await Task.Delay(250);
            var originalSize = viewer.AppWindow.Size;
            try
            {
                viewer.AppWindow.Resize(new global::Windows.Graphics.SizeInt32(300, 450));
                await RenderAsync(root, 300, 450, Path.Combine(output, "synthetic-seamless-compact-title.png"));
                var compactTitle = GetPrivateField<TextBlock>(viewer, "seamlessTitle");
                var compactCommands = GetPrivateField<Border>(viewer, "seamlessCommandSurface");
                var compactTitleBounds = compactTitle.TransformToVisual(root).TransformBounds(new(0, 0, compactTitle.ActualWidth, compactTitle.ActualHeight));
                var compactCommandBounds = compactCommands.TransformToVisual(root).TransformBounds(new(0, 0, compactCommands.ActualWidth, compactCommands.ActualHeight));
                if (compactTitleBounds.Right > compactCommandBounds.Left + .5 ||
                    Math.Abs((compactTitleBounds.Left + compactTitleBounds.Right) / 2 - root.ActualWidth / 2) > 2)
                    throw new InvalidOperationException("The compact title must remain centered and clear of the caption commands.");
                viewer.AppWindow.Resize(new global::Windows.Graphics.SizeInt32(380, 450));
                await RenderAsync(root, 380, 450, Path.Combine(output, "synthetic-seamless-narrow.png"));
                await CheckRenderedTitleCenterAsync(Path.Combine(output, "synthetic-seamless-narrow.png"), 380);
                var title = GetPrivateField<TextBlock>(viewer, "seamlessTitle");
                if (title.TextTrimming == TextTrimming.None)
                    throw new InvalidOperationException("The narrow seamless title must trim long window names.");
                InvokeButton(button);
                await UntilAsync(() => VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)
                    .Any(popup => popup.Child is FlyoutPresenter item && ReferenceEquals(item.Content, flyout.Content)), "narrow viewer dropdown");
                if (flyout.Content is ScrollViewer narrowScroll) narrowScroll.ChangeView(null, 0, null, true);
                await Task.Delay(500);
                var narrowPresenter = VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)
                    .Select(popup => popup.Child).OfType<FlyoutPresenter>().Single(item => ReferenceEquals(item.Content, flyout.Content));
                await RenderPresentedAsync(narrowPresenter, Path.Combine(output, "synthetic-seamless-menu-narrow.png"));
            }
            finally
            {
                flyout.Hide();
                viewer.AppWindow.Resize(originalSize);
                root.Width = 800;
                root.Height = 450;
                root.Measure(new global::Windows.Foundation.Size(800, 450));
                root.Arrange(new global::Windows.Foundation.Rect(0, 0, 800, 450));
                root.UpdateLayout();
            }
            Console.WriteLine("PASS immersive title button opens the shared Sill viewer dropdown.");
        }
        finally
        {
            flyout.Hide();
            flyout.ShowMode = previousMode;
        }
    }

    private static void CheckFloatingInput(ViewerWindow viewer)
    {
        var style = GetPrivateField<RadioButtons>(viewer, "seamlessHeaderStyle");
        var icon = GetPrivateField<ToggleSwitch>(viewer, "showStreamingIcon");
        var left = GetPrivateField<Border>(viewer, "leftRevealArea");
        var right = GetPrivateField<Border>(viewer, "rightRevealArea");
        var commands = GetPrivateField<Border>(viewer, "seamlessCommandSurface");
        var menu = GetPrivateField<Border>(viewer, "seamlessMenuSurface");
        var held = GetPrivateField<HashSet<string>>(viewer, "heldButtons");
        int previousStyle = style.SelectedIndex;
        bool previousIcon = icon.IsOn;
        try
        {
            InvokePrivate(viewer, "SetSeamlessCommandsVisible", false);
            style.SelectedIndex = 0;
            icon.IsOn = true;
            if (left.IsHitTestVisible || right.Visibility != Visibility.Collapsed || commands.IsHitTestVisible ||
                !menu.IsHitTestVisible || !viewer.CanRevealSeamlessOnHover(false) || viewer.CanRevealSeamlessOnHover(true))
                throw new InvalidOperationException("Floating controls intercept hidden areas or reveal while a mouse button is held.");
            if (viewer.EnteredFloatingReveal(true, false) || viewer.EnteredFloatingReveal(false, false) ||
                !viewer.EnteredFloatingReveal(true, false))
                throw new InvalidOperationException("Floating controls must reveal only after a deliberate hover entry.");
            viewer.EnteredFloatingReveal(false, false);
            held.Add("left");
            if (viewer.CanRevealSeamlessOnHover(false) || viewer.EnteredFloatingReveal(true, false))
                throw new InvalidOperationException("Floating controls revealed during a captured remote drag.");
            held.Remove("left");
            icon.IsOn = false;
            if (menu.Opacity == 0 && menu.IsHitTestVisible)
                throw new InvalidOperationException("A hidden streaming icon intercepts pointer input.");
            viewer.RevealFloatingTouchControls();
            if (!commands.IsHitTestVisible || !menu.IsHitTestVisible)
                throw new InvalidOperationException("Floating controls were inaccessible after lifting a finger.");
            var root = (FrameworkElement)viewer.Content;
            root.UpdateLayout();
            var revealBounds = left.TransformToVisual(root).TransformBounds(new(0, 0, left.ActualWidth, left.ActualHeight));
            var menuBounds = menu.TransformToVisual(root).TransformBounds(new(0, 0, menu.ActualWidth, menu.ActualHeight));
            var commandBounds = commands.TransformToVisual(root).TransformBounds(new(0, 0, commands.ActualWidth, commands.ActualHeight));
            if (menuBounds.Width <= 0 || commandBounds.Width <= 0 || menuBounds.Right > commandBounds.Left)
                throw new InvalidOperationException("The streaming controls must appear to the left of the window commands.");
            if (Math.Abs(revealBounds.Left - menuBounds.Left) > 1 || menuBounds.Right > revealBounds.Right + 1)
                throw new InvalidOperationException("The floating reveal area does not align with the streaming controls menu.");
            style.SelectedIndex = previousStyle;
            if (!left.IsHitTestVisible || right.Visibility != Visibility.Visible)
                throw new InvalidOperationException("The title strip lost its reveal controls.");
        }
        finally
        {
            held.Remove("left");
            icon.IsOn = false;
            if (menu.Opacity == 0 && menu.IsHitTestVisible)
                throw new InvalidOperationException("A hidden streaming icon intercepts pointer input.");
            viewer.RevealSeamlessCommands();
            if (!commands.IsHitTestVisible || !menu.IsHitTestVisible)
                throw new InvalidOperationException("Revealed floating controls did not accept input.");
            style.SelectedIndex = previousStyle;
            icon.IsOn = previousIcon;
            viewer.RevealSeamlessCommands();
        }
    }

    private static void CheckTitleStripHover(ViewerWindow viewer, FrameworkElement root)
    {
        var strip = GetPrivateField<Border>(viewer, "seamlessTitleStrip");
        var host = GetPrivateField<Canvas>(viewer, "seamlessBackdropHost");
        var clip = (RectangleGeometry)host.Clip;
        var stripBounds = strip.TransformToVisual(root).TransformBounds(new(0, 0, strip.ActualWidth, strip.ActualHeight));
        var shadedBounds = host.TransformToVisual(root).TransformBounds(clip.Rect);
        if (shadedBounds.Bottom > stripBounds.Bottom + .5 || Math.Abs(shadedBounds.Top - stripBounds.Top) > .5)
            throw new InvalidOperationException("The title strip hover effect crossed into the streamed app.");
        var reveal = GetPrivateField<Border>(viewer, "rightRevealArea");
        var commands = GetPrivateField<Border>(viewer, "seamlessCommandSurface");
        if (reveal.Visibility != Visibility.Visible || !reveal.IsHitTestVisible || reveal.ActualWidth + .5 < commands.ActualWidth)
            throw new InvalidOperationException("The title strip reveal area must cover the window commands.");
        var buttons = GetPrivateField<StackPanel>(viewer, "seamlessWindowCommands").Children.OfType<Button>()
            .Append(GetPrivateField<Button>(viewer, "seamlessMenuButton"));
        foreach (var button in buttons)
        {
            button.ApplyTemplate();
            VisualStateManager.GoToState(button, "PointerOver", false);
            var presenter = Elements<ContentPresenter>(button).First();
            if (button.BorderThickness != new Thickness(0) ||
                presenter.Background is SolidColorBrush brush && brush.Opacity * brush.Color.A > 0)
                throw new InvalidOperationException("An immersive caption button drew an opaque hover rectangle or border.");
            VisualStateManager.GoToState(button, "Normal", false);
        }
    }

    private static void CheckSeamlessClientInput(ViewerWindow viewer)
    {
        var regions = Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(viewer.AppWindow.Id)
            .GetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Passthrough);
        int inset = ViewerChromeNative.ResizeBorder(WinRT.Interop.WindowNative.GetWindowHandle(viewer));
        var client = viewer.AppWindow.ClientSize;
        if (!regions.Any(rect => rect.X == inset && rect.Y == inset &&
            rect.Width == client.Width - inset * 2 && rect.Height == client.Height - inset * 2))
            throw new InvalidOperationException("The seamless client input region did not follow the native window size and resize border.");
    }
}
