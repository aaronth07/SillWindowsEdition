using System.Threading.Channels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Sill.Windows.Networking;
using Sill.Windows.Protocol;
using Sill.Windows.Viewer;
using Windows.Foundation;

namespace Sill.Windows.UiTests;

public sealed partial class TestApplication
{
    private static async Task CheckDesktopFullScreenAsync(string output, string state, string encoder)
    {
        string directory = Directory.CreateDirectory(Path.Combine(state, "desktop-full-screen")).FullName;
        using var identity = HostIdentity.CreateEphemeral();
        var viewer = new ViewerWindow(new ViewerClient(identity, Path.Combine(directory, "hosts.dpapi"), encoder), false, directory);
        using var session = new CancellationTokenSource();
        SetPrivateField(viewer, "outbound", Channel.CreateUnbounded<WireMessage>());
        SetPrivateField(viewer, "session", session);
        try
        {
            var root = (Grid)viewer.Content;
            var stage = GetPrivateField<RemoteViewport>(viewer, "stage");
            var border = GetPrivateField<Border>(viewer, "canvasBorder");
            var toolbar = GetPrivateField<Grid>(viewer, "viewingToolbar");
            var desktop = Catalog(new(SourceKind.Desktop), []);
            ApplyCatalog(viewer, desktop);
            var source = SetSyntheticPicture(viewer);
            string PathFor(string name) => Path.Combine(output, $"desktop-full-screen-{name}.png");
            await RenderAsync(root, 820, 550, PathFor("windowed"));

            // Exercise the same layout and transform as F11 at repeatable timestamps,
            // without moving a native window onto the interactive desktop.
            void ChangeLayout(bool entering)
            {
                InvokePrivate(viewer, "PrepareFullScreenTransition");
                InvokePrivate(viewer, "ApplyFullScreenLayout", entering);
                var size = entering ? new Size(960, 600) : new Size(820, 550);
                root.Width = size.Width;
                root.Height = size.Height;
                root.Measure(size);
                root.Arrange(new Rect(0, 0, size.Width, size.Height));
                InvokePrivate(viewer, "BeginFullScreenTransition");
            }

            Point Center() => stage.TransformToVisual(root).TransformPoint(new(stage.ActualWidth / 2, stage.ActualHeight / 2));
            void Progress(double fraction) => InvokePrivate(viewer, "SetFullScreenProgress", fraction);
            void RequireCenter(Point expected)
            {
                var actual = Center();
                if (Math.Abs(actual.X - expected.X) > 1 || Math.Abs(actual.Y - expected.Y) > 1)
                    throw new InvalidOperationException("The desktop shifted when the full-screen transition started or reversed.");
            }

            var initial = Center();
            ChangeLayout(true);
            RequireCenter(initial);
            double scale = ((CompositeTransform)border.RenderTransform).ScaleX;
            Progress(.25);
            await RenderAsync(root, 960, 600, PathFor("expanding"));
            var intermediate = Center();
            var hit = viewer.PicturePointAt(intermediate);
            if (border.RenderTransform is not CompositeTransform motion || motion.ScaleX <= scale || motion.ScaleX >= 1 ||
                motion.ScaleX != motion.ScaleY || toolbar.Visibility != Visibility.Collapsed || hit is not { } point ||
                Math.Abs(point.X - stage.ActualWidth / 2) > 1 || Math.Abs(point.Y - stage.ActualHeight / 2) > 1)
                throw new InvalidOperationException("Intermediate full-screen scaling or desktop input mapping failed.");

            ChangeLayout(false);
            RequireCenter(intermediate);
            Progress(1);
            RequireCenter(initial);
            if (toolbar.Visibility != Visibility.Visible || border.RenderTransform is CompositeTransform ||
                GetPrivateField<Image>(viewer, "picture").Source != source)
                throw new InvalidOperationException("Reversing full screen failed to restore the live desktop and toolbar.");

            ChangeLayout(true);
            Progress(1);
            await RenderAsync(root, 960, 600, PathFor("expanded"));
            ChangeLayout(false);
            Progress(.3);
            ApplyCatalog(viewer, desktop with { Locked = true });
            if (border.RenderTransform is CompositeTransform || GetPrivateField<Image>(viewer, "picture").Source is not null ||
                viewer.AppWindow.IsVisible)
                throw new InvalidOperationException("Locking the desktop during full-screen exit retained the transition or picture.");
            Console.WriteLine("PASS desktop full-screen expansion, input mapping, reversal, restoration and lock.");
        }
        finally { viewer.Close(); }
    }
}
