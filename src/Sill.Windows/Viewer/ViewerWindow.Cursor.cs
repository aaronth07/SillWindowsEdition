using System.Runtime.InteropServices;
using System.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.UI.ViewManagement;
using Sill.Windows.Protocol;

namespace Sill.Windows.Viewer;

internal static class HiddenCursorFactory
{
    private const int CursorSize = 32;
    private const string RuntimeClassName = "Microsoft.UI.Input.InputCursor";
    private static readonly Guid InteropId = new("ac6f5065-90c4-46ce-beb7-05e138e54117");

    internal static InputCursor CreateTransparent()
    {
        int stride = ((CursorSize + 15) / 16) * 2;
        byte[] andPlane = Enumerable.Repeat((byte)0xff, stride * CursorSize).ToArray();
        byte[] xorPlane = new byte[stride * CursorSize];
        nint handle = CreateCursor(GetModuleHandleW(null), 0, 0, CursorSize, CursorSize, andPlane, xorPlane);
        if (handle == 0) throw new Win32Exception(Marshal.GetLastWin32Error());

        try
        {
            Marshal.ThrowExceptionForHR(WindowsCreateString(RuntimeClassName, (uint)RuntimeClassName.Length, out nint className));
            try
            {
                Guid iid = InteropId;
                Marshal.ThrowExceptionForHR(RoGetActivationFactory(className, ref iid, out nint factory));
                try
                {
                    var interop = (IInputCursorStaticsInterop)Marshal.GetObjectForIUnknown(factory);
                    try
                    {
                        Marshal.ThrowExceptionForHR(interop.CreateFromHCursor(handle, out nint cursorAbi));
                        if (cursorAbi == 0) throw new InvalidOperationException("Windows did not create an input cursor.");
                        try { return WinRT.MarshalInterface<InputCursor>.FromAbi(cursorAbi); }
                        finally { Marshal.Release(cursorAbi); }
                    }
                    finally { Marshal.ReleaseComObject(interop); }
                }
                finally { Marshal.Release(factory); }
            }
            finally { _ = WindowsDeleteString(className); }
        }
        finally { _ = DestroyCursor(handle); }
    }

    [ComImport]
    [Guid("ac6f5065-90c4-46ce-beb7-05e138e54117")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IInputCursorStaticsInterop
    {
        void GetIids(out uint iidCount, out nint iids);
        void GetRuntimeClassName(out nint className);
        void GetTrustLevel(out int trustLevel);

        [PreserveSig]
        int CreateFromHCursor(nint cursor, out nint inputCursor);
    }

    [DllImport("combase.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string source, uint length, out nint value);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(nint value);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(nint activatableClassId, ref Guid iid, out nint factory);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetModuleHandleW", ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string? moduleName);

    [DllImport("user32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern nint CreateCursor(nint instance, int xHotSpot, int yHotSpot, int width, int height,
        [In] byte[] andPlane, [In] byte[] xorPlane);

    [DllImport("user32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyCursor(nint cursor);
}

internal sealed class RemoteViewport : ContentControl
{
    private readonly InputSystemCursor defaultCursor = InputSystemCursor.Create(InputSystemCursorShape.Arrow);
    private readonly InputSystemCursor textCursor = InputSystemCursor.Create(InputSystemCursorShape.IBeam);
    private readonly InputCursor? transparentCursor;
    private bool cursorDisposed;
    internal bool HasTransparentCursor => transparentCursor is not null;
    internal bool UsesTransparentCursor => transparentCursor is not null && ReferenceEquals(ProtectedCursor, transparentCursor);
    internal bool UsesTextCursor => ReferenceEquals(ProtectedCursor, textCursor);

    internal RemoteViewport()
    {
        ProtectedCursor = defaultCursor;
        try { transparentCursor = HiddenCursorFactory.CreateTransparent(); }
        catch (Exception error) when (error is COMException or Win32Exception or ArgumentException or InvalidCastException or NotImplementedException or PlatformNotSupportedException or InvalidOperationException) { }
    }

    internal void SetRemoteCursorVisible(bool visible, bool text = false)
    {
        var desired = visible && transparentCursor is not null ? transparentCursor : text ? textCursor : defaultCursor;
        if (!cursorDisposed && !ReferenceEquals(ProtectedCursor, desired)) ProtectedCursor = desired;
    }

    internal void DisposeCursor()
    {
        if (cursorDisposed) return;
        cursorDisposed = true;
        ProtectedCursor = defaultCursor;
        transparentCursor?.Dispose();
        textCursor.Dispose();
        defaultCursor.Dispose();
    }
}

internal static class ViewerCursorPolicy
{
    internal static bool UsesHostCursor(SourceKind source, bool directlyHovered, bool canControl = true)
        => source is SourceKind.Desktop or SourceKind.Window && (directlyHovered || !canControl);

    internal static bool ShouldAcceptHostPosition(int heldButtonCount, long seenInput, long sentInputCount)
        => heldButtonCount == 0 && seenInput >= sentInputCount;
}

internal static class ViewerCursorGeometry
{
    internal static Point? ToStage(Point normalized, double stageWidth, double stageHeight, int imageWidth, int imageHeight,
        ViewerPictureSize size, double scale, bool alignLeading = false)
    {
        if (!double.IsFinite(normalized.X) || !double.IsFinite(normalized.Y) || normalized.X is < 0 or > 1 || normalized.Y is < 0 or > 1 ||
            !double.IsFinite(stageWidth) || !double.IsFinite(stageHeight) || stageWidth <= 0 || stageHeight <= 0 ||
            imageWidth <= 0 || imageHeight <= 0 || !double.IsFinite(scale) || scale <= 0) return null;
        double zoom = size == ViewerPictureSize.Fill ? Math.Max(stageWidth / imageWidth, stageHeight / imageHeight) : Math.Min(stageWidth / imageWidth, stageHeight / imageHeight);
        double width = size == ViewerPictureSize.ActualPixels ? imageWidth / scale : imageWidth * zoom;
        double height = size == ViewerPictureSize.ActualPixels ? imageHeight / scale : imageHeight * zoom;
        double left = alignLeading && size == ViewerPictureSize.Fill ? 0 : (stageWidth - width) / 2;
        double top = alignLeading && size == ViewerPictureSize.Fill ? 0 : (stageHeight - height) / 2;
        var point = new Point(left + normalized.X * width, top + normalized.Y * height);
        return point.X < 0 || point.Y < 0 || point.X > stageWidth || point.Y > stageHeight ? null : point;
    }

    internal static bool ValidShape(RemoteCursor cursor) => double.IsFinite(cursor.HotspotX) && double.IsFinite(cursor.HotspotY) &&
        cursor.Width is > 0 and <= 512 && cursor.Height is > 0 and <= 512 &&
        cursor.HotspotX >= 0 && cursor.HotspotX <= cursor.Width && cursor.HotspotY >= 0 && cursor.HotspotY <= cursor.Height &&
        cursor.Image.Length is > 0 and <= 524288;

    internal static bool ContainsPicturePoint(Point point, double stageWidth, double stageHeight, int imageWidth, int imageHeight,
        ViewerPictureSize size, double scale, bool roundedWindow, bool alignLeading)
    {
        if (ViewerGeometry.MapPointer(point, stageWidth, stageHeight, imageWidth, imageHeight, size, scale, false, alignLeading) is null)
            return false;
        if (!roundedWindow) return true;
        var clip = ViewerCornerMaskGeometry.ForPicture(stageWidth, stageHeight, imageWidth, imageHeight, size, scale, alignLeading);
        if (clip is not { } bounds) return false;
        return InsideCorner(bounds.Left, bounds.Top, bounds.TopLeftRadius, false, false) &&
            InsideCorner(bounds.Right, bounds.Top, bounds.TopRightRadius, true, false) &&
            InsideCorner(bounds.Right, bounds.Bottom, bounds.BottomRightRadius, true, true) &&
            InsideCorner(bounds.Left, bounds.Bottom, bounds.BottomLeftRadius, false, true);

        bool InsideCorner(double x, double y, double radius, bool right, bool bottom)
        {
            if (radius <= 0) return true;
            double dx = right ? x - point.X : point.X - x;
            double dy = bottom ? y - point.Y : point.Y - y;
            return dx >= radius || dy >= radius ||
                (dx - radius) * (dx - radius) + (dy - radius) * (dy - radius) <= radius * radius;
        }
    }
}

internal sealed partial class ViewerWindow
{
    private readonly Canvas cursorLayer = new() { IsHitTestVisible = false };
    private readonly Image cursorImage = new() { Stretch = Stretch.Fill, Visibility = Visibility.Collapsed };
    // Legacy hosts may omit shapes. Use a fixed arrow until a real host image arrives.
    private readonly Polygon cursorArrow = new()
    {
        Points = new PointCollection { new(1, 1), new(1, 20), new(6, 15), new(10, 24), new(14, 22), new(10, 14), new(18, 14) },
        Fill = new SolidColorBrush(Colors.Black), Stroke = new SolidColorBrush(Colors.White), StrokeThickness = 1.2
    };
    private RemoteCursor? latestRemoteCursor;
    private RemotePointer? latestRemotePointer;
    private RemoteCursor? displayedRemoteCursor;
    private Point? hostCursorPosition;
    private readonly Storyboard cursorExit = new();
    private bool fadingCursor, decodingCursor;
    private long cursorGeneration, sentInputCount;

    private void ConfigureRemoteCursor(Grid video)
    {
        cursorLayer.Children.Add(cursorImage);
        cursorLayer.Children.Add(cursorArrow);
        cursorLayer.Visibility = Visibility.Collapsed;
        video.Children.Add(cursorLayer);
        video.SizeChanged += (_, _) =>
        {
            cursorLayer.Clip = new RectangleGeometry { Rect = new Rect(0, 0, Math.Max(0, video.ActualWidth), Math.Max(0, video.ActualHeight)) };
            UpdateRemoteCursorPosition();
        };
        var fade = new DoubleAnimation { To = 0, Duration = TimeSpan.FromMilliseconds(90) };
        Storyboard.SetTarget(fade, cursorLayer);
        Storyboard.SetTargetProperty(fade, "Opacity");
        cursorExit.Children.Add(fade);
        cursorExit.Completed += (_, _) => { if (fadingCursor) HideCursorLayer(); };
        Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated)
            {
                UpdateRemoteCursorPositionCore(false);
                return;
            }
            UpdateRemoteCursorPosition();
            // WinUI may replace the cursor again as activation finishes.
            DispatcherQueue.TryEnqueue(UpdateRemoteCursorPosition);
        };
        stage.GotFocus += (_, _) => UpdateRemoteCursorPosition();
        stage.PointerEntered += RefreshMouseCursor;
        stage.PointerPressed += RefreshMouseCursor;
        stage.PointerReleased += RefreshMouseCursor;
        stage.PointerCaptureLost += RefreshMouseCursor;
        stage.PointerExited += RefreshMouseCursor;
        stage.PointerCanceled += RefreshMouseCursor;

        void RefreshMouseCursor(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
        {
            if (args.Pointer.PointerDeviceType == PointerDeviceType.Mouse) UpdateRemoteCursorPosition();
        }
    }

    private void AcceptRemotePointer(RemotePointer pointer)
    {
        titlebarPointer = pointer;
        long seen = pointer.Seen ?? 0;
        long sent = Volatile.Read(ref sentInputCount);
        if (seen >= sent && pointer.Inside == false)
            hostCursorPosition = null;
        else if (ViewerCursorPolicy.ShouldAcceptHostPosition(heldButtons.Count, seen, sent))
            hostCursorPosition = pointer.Inside == true && pointer.X is { } x && pointer.Y is { } y &&
                double.IsFinite(x) && double.IsFinite(y) && x is >= 0 and <= 1 && y is >= 0 and <= 1 ? new Point(x, y) : null;
        UpdateRemoteCursorPosition();
    }

    private async void PumpRemoteCursor()
    {
        if (Interlocked.Exchange(ref latestRemotePointer, null) is { } pointer) AcceptRemotePointer(pointer);
        else UpdateRemoteCursorPosition();
        if (locked || session is null) { Interlocked.Exchange(ref latestRemoteCursor, null); return; }
        if (decodingCursor || Interlocked.Exchange(ref latestRemoteCursor, null) is not { } cursor || !ViewerCursorGeometry.ValidShape(cursor)) return;
        decodingCursor = true;
        long generation = cursorGeneration;
        try
        {
            var bitmap = await ReadSmallImageAsync(cursor.Image, BitmapDecoder.PngDecoderId, 1024, 0);
            if (bitmap is null || windowClosed || generation != cursorGeneration || locked || session is null) return;
            displayedRemoteCursor = cursor;
            cursorImage.Source = bitmap;
            cursorImage.Width = cursor.Width; cursorImage.Height = cursor.Height;
            if (fadingCursor) HideCursorLayer();
            cursorImage.Visibility = Visibility.Visible;
            cursorArrow.Visibility = Visibility.Collapsed;
            UpdateRemoteCursorPosition();
        }
        catch (Exception error) when (error is IOException or COMException or ArgumentException) { }
        finally { decodingCursor = false; }
    }

    private bool IsPicturePoint(Point point) => ViewerCursorGeometry.ContainsPicturePoint(point,
        stage.ActualWidth, stage.ActualHeight, imageWidth, imageHeight, EffectivePictureSize,
        stage.XamlRoot?.RasterizationScale ?? 1, sources.SelectedItem is SourceRow { Source.Kind: SourceKind.Window }, isSeamless);

    private bool IsDirectlyHoveringPicture()
    {
        // Alt+Tab and capture changes need not produce PointerEntered or PointerMoved.
        if (!CanControl || PictureResetIsPending || session is null || sourceRequest is not null ||
            inNativeMoveSize || finderDrag is not null || touch.Count != 0 || pen.IsDown ||
            GetForegroundWindow() != WindowHandle || !GetCursorPos(out var point)) return false;
        nint hit = WindowFromPoint(point);
        if ((hit != WindowHandle && !IsChild(WindowHandle, hit)) || !ViewerChromeNative.IsClientPoint(WindowHandle, point.X, point.Y)) return false;
        if (!ScreenToClient(WindowHandle, ref point)) return false;
        if (interfaceRoot.XamlRoot is not { } root || VisualTreeHelper.GetOpenPopupsForXamlRoot(root)
            .Any(popup => popup.IsLightDismissEnabled || popup.Child is FlyoutPresenter or MenuFlyoutPresenter)) return false;
        double scale = root.RasterizationScale;
        var rootPoint = new Point(point.X / scale, point.Y / scale);
        if (PicturePointAt(rootPoint) is not { } hovered) return false;
        lastPointer = hovered;
        return true;
    }

    internal Point? PicturePointAt(Point rootPoint)
    {
        DependencyObject? element = VisualTreeHelper.FindElementsInHostCoordinates(rootPoint, interfaceRoot).FirstOrDefault();
        while (element is not null && element != stage) element = VisualTreeHelper.GetParent(element);
        if (element != stage) return null;
        var hovered = interfaceRoot.TransformToVisual(stage).TransformPoint(rootPoint);
        return IsPicturePoint(hovered) ? hovered : null;
    }

    private void SynchronizeLocalCursor()
    {
        // Reapply only after a fresh client and picture hit, even if ProtectedCursor is unchanged.
        nint desired = stage.UsesTransparentCursor ? 0 : LoadCursorW(0, stage.UsesTextCursor ? 32513 : 32512);
        if ((desired != 0 || stage.UsesTransparentCursor) && GetCursor() != desired) _ = SetCursor(desired);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint { public int X; public int Y; }
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetCursor();
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SetCursor(nint cursor);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint LoadCursorW(nint instance, nint cursorName);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out CursorPoint point);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint WindowFromPoint(CursorPoint point);
    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsChild(nint window, nint child);
    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(nint window, ref CursorPoint point);

    private void ResetRemoteCursor(bool clearShape = false)
    {
        titlebarPointer = null;
        titlebarPress = null;
        selectingTitlebarText = false;
        hostCursorPosition = null;
        Interlocked.Exchange(ref latestRemotePointer, null);
        HideCursorLayer();
        stage.SetRemoteCursorVisible(false);
        if (!clearShape) return;
        cursorGeneration++;
        Interlocked.Exchange(ref latestRemoteCursor, null);
        displayedRemoteCursor = null;
        cursorImage.Source = null;
        cursorImage.Visibility = Visibility.Collapsed;
        cursorArrow.Visibility = Visibility.Visible;
        sentInputCount = 0;
    }

    private void UpdateRemoteCursorPosition()
    {
        if (windowClosed) return;
        bool hovered = IsDirectlyHoveringPicture();
        UpdateRemoteCursorPositionCore(hovered);
        if (hovered) SynchronizeLocalCursor();
    }

    private void HideCursorLayer(bool fade = false)
    {
        if (fade && cursorLayer.Visibility == Visibility.Visible)
        {
            if (fadingCursor) return;
            if (!accessibilitySettings.HighContrast && new UISettings().AnimationsEnabled)
            {
                fadingCursor = true;
                cursorExit.Begin();
                return;
            }
        }
        cursorLayer.Visibility = Visibility.Collapsed;
        CancelCursorExit();
    }

    private void CancelCursorExit()
    {
        if (!fadingCursor) return;
        fadingCursor = false;
        cursorExit.Stop();
    }

    private void UpdateRemoteCursorPositionCore(bool directlyHovered)
    {
        SourceKind source = (sources.SelectedItem as SourceRow)?.Source.Kind ?? SourceKind.None;
        bool available = !PictureResetIsPending && session is not null && outbound is not null &&
            sourceRequest is null && imageWidth > 0 && imageHeight > 0;
        bool interactive = CanControl;
        bool text = available && interactive && directlyHovered &&
            (selectingTitlebarText || TitlebarTargetAt(lastPointer) == TitlebarTarget.Text);
        Point? position = null;
        if (available && !text && ViewerCursorPolicy.UsesHostCursor(source, directlyHovered, interactive))
        {
            // Host telemetry can lag a local re-entry. Only monitoring uses the host's position.
            if (interactive && stage.HasTransparentCursor && IsPicturePoint(lastPointer)) position = lastPointer;
            else if (!interactive && hostCursorPosition is { } host)
                position = ViewerCursorGeometry.ToStage(host, stage.ActualWidth, stage.ActualHeight, imageWidth, imageHeight,
                    EffectivePictureSize, stage.XamlRoot?.RasterizationScale ?? 1, isSeamless);
        }
        stage.SetRemoteCursorVisible(interactive && position is not null, text);
        if (position is not { } point)
        {
            HideCursorLayer(fade: available && interactive && !directlyHovered);
            return;
        }
        CancelCursorExit();
        cursorLayer.Visibility = Visibility.Visible;
        UIElement sprite = displayedRemoteCursor is null ? cursorArrow : cursorImage;
        Canvas.SetLeft(sprite, point.X - (displayedRemoteCursor?.HotspotX ?? 1));
        Canvas.SetTop(sprite, point.Y - (displayedRemoteCursor?.HotspotY ?? 1));
    }
}
