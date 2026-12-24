using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Sill.Windows.Files;
using Sill.Windows.Protocol;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage;
using Windows.System;

namespace Sill.Windows.Viewer;

internal sealed partial class ViewerWindow
{
    private readonly Button filesButton = new() { Visibility = Visibility.Collapsed };
    private readonly Button getFilesButton = new() { Content = "Get files from host" };
    private readonly TextBlock fileHelp = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 290 };
    private readonly Border fileCard = new()
    {
        Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(8), MaxWidth = 430,
        CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 8, 12, 8)
    };
    private readonly TextBlock fileStatus = new() { TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock fileQuestion = new() { TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock receiveStatus = new() { Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel fileConsent = new() { Spacing = 6, Visibility = Visibility.Collapsed };
    private readonly Button dragReceived = new() { Content = "Drag received files", CanDrag = true, Visibility = Visibility.Collapsed };
    private readonly Button cancelFiles = new() { Content = "Cancel transfer", Visibility = Visibility.Collapsed };
    private readonly Button dismissFiles = new() { Content = "Dismiss" };
    private readonly DispatcherTimer fileReceiptTimer = new();
    private readonly StackPanel fileActions = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private ViewerFileSession? fileSession;
    private TaskCompletionSource<bool>? fileDecision;
    private IReadOnlyList<string> receivedPaths = [];
    private (uint Id, Point Start, TransferDragPoint Target, bool AcrossEdge, long Generation)? finderPress;
    private TransferDragPoint? finderDrag;
    private DeferredStorageItems? finderDragProvider;
    private long nextFileProgress;
    private bool fileOperation;

    private void ConfigureFiles()
    {
        fileReceiptTimer.Interval = TimeSpan.FromSeconds(Math.Max(6u, new global::Windows.UI.ViewManagement.UISettings().MessageDuration));
        fileReceiptTimer.Tick += (_, _) =>
        {
            fileReceiptTimer.Stop();
            fileStatus.Text = "";
            UpdateFileCard();
        };
        SetToolbarIcon(filesButton, "\uE8B7", "Transfer files");
        var send = new Button { Content = "Send files" };
        send.Click += async (_, _) =>
        {
            filesButton.Flyout?.Hide();
            if (fileSession is not { } exchange || !exchange.Allowed(1) || fileOperation || session is not { } owner) return;
            try
            {
                var paths = await PickLocalFilesAsync(AppWindow.Id, "Send files to host", owner.Token);
                if (paths.Count > 0 && ReferenceEquals(fileSession, exchange)) await SendFilesAsync(paths, null, null);
            }
            catch (Exception e) when (FileError(e)) { if (!owner.IsCancellationRequested) ShowFileStatus(FileErrorText(e)); }
        };
        getFilesButton.Click += async (_, _) =>
        {
            filesButton.Flyout?.Hide();
            if (fileSession is not { } exchange || session is not { } owner || fileOperation) return;
            try
            {
                SetFileOperation(true, "Choose files on the host.");
                await exchange.GetFilesAsync(null, owner.Token);
            }
            catch (Exception e) when (FileError(e)) { if (!owner.IsCancellationRequested) ShowFileStatus(FileErrorText(e)); }
            finally { if (ReferenceEquals(fileSession, exchange)) SetFileOperation(false); }
        };
        var fileMenu = new StackPanel { Spacing = 8 };
        fileMenu.Children.Add(send); fileMenu.Children.Add(getFilesButton); fileMenu.Children.Add(fileHelp);
        filesButton.Flyout = new Flyout { Content = fileMenu };
        fileCard.Background = ThemeBrush("SolidBackgroundFillColorSecondaryBrush");
        var content = new StackPanel { Spacing = 6 };
        AutomationProperties.SetLiveSetting(fileStatus, AutomationLiveSetting.Polite);
        content.Children.Add(fileStatus);
        content.Children.Add(receiveStatus);
        var accept = new Button { Content = "Receive files", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        var decline = new Button { Content = "Decline" };
        accept.Click += (_, _) => fileDecision?.TrySetResult(true);
        decline.Click += (_, _) => fileDecision?.TrySetResult(false);
        var answers = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        answers.Children.Add(accept); answers.Children.Add(decline);
        fileConsent.Children.Add(fileQuestion); fileConsent.Children.Add(answers); content.Children.Add(fileConsent);
        dragReceived.DragStarting += BeginReceivedDrag;
        AutomationProperties.SetHelpText(dragReceived, "Drag these files into File Explorer or another application.");
        cancelFiles.Click += async (_, _) =>
        {
            try { if (fileSession is { } exchange) await exchange.StopAsync(); }
            catch (Exception error) when (FileError(error)) { ShowFileStatus(FileErrorText(error)); }
        };
        dismissFiles.Click += (_, _) => { fileStatus.Text = ""; receivedPaths = []; UpdateFileCard(); };
        fileActions.Children.Add(dragReceived); fileActions.Children.Add(cancelFiles); fileActions.Children.Add(dismissFiles);
        content.Children.Add(fileActions);
        fileCard.Child = content;
        Grid.SetRow(fileCard, 5); interfaceRoot.Children.Add(fileCard);
        stage.AllowDrop = true;
        stage.DragOver += FileDragOver;
        stage.Drop += FilesDropped;
        stage.DragStarting += BeginFinderDrag;
    }

    internal static async Task<IReadOnlyList<string>> PickLocalFilesAsync(Microsoft.UI.WindowId window, string title, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(window) { Title = title };
        picker.FileTypeFilter.Add("*");
        var result = await picker.PickMultipleFilesAsync().AsTask(ct);
        return result?.Select(item => item.Path).ToArray() ?? [];
    }

    private void UpdateFileControls()
    {
        bool available = fileSession?.Allowed(1) == true;
        if (!available) filesButton.Flyout?.Hide();
        filesButton.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        filesButton.IsEnabled = available && !fileOperation;
        getFilesButton.Visibility = fileSession?.Allowed(2) == true ? Visibility.Visible : Visibility.Collapsed;
        fileHelp.Text = currentCatalog?.FilesDrag >= 1
            ? "Drop files onto the picture, or drag a selected Finder file out to Windows. Hold Alt to start a Windows drag immediately."
            : "Drop files onto the picture to send them to the host.";
    }

    private void FileDragOver(object sender, DragEventArgs args)
    {
        if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;
        bool accepts = CanAcceptFileDrop(args.DataView);
        args.AcceptedOperation = accepts ? DataPackageOperation.Copy : DataPackageOperation.None;
        if (accepts) args.DragUIOverride.Caption = "Copy to " + (currentCatalog?.MacName ?? "host");
        args.Handled = true;
    }

    internal bool CanAcceptFileDrop(DataPackageView data) => !fileOperation && finderDrag == null &&
        fileSession?.Allowed(1) == true && data.Contains(StandardDataFormats.StorageItems);

    private async void FilesDropped(object sender, DragEventArgs args)
    {
        var exchange = fileSession;
        if (exchange?.Allowed(1) != true || fileOperation || finderDrag != null ||
            !args.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var defer = args.GetDeferral();
        long revision = exchange.Generation;
        var point = Position(args.GetPosition(stage), false);
        var source = currentCatalog is { } current ? SourceChoice.Parse(current.Active) : null;
        string[] paths;
        try
        {
            args.AcceptedOperation = DataPackageOperation.Copy;
            args.Handled = true;
            var items = await args.DataView.GetStorageItemsAsync();
            if (items.Count is < 1 or > FileTransferCodec.MaxFiles || items.Any(item => item is not StorageFile || string.IsNullOrEmpty(item.Path)))
            { ShowFileStatus("Choose up to 500 files. Folders cannot be transferred."); return; }
            paths = items.Select(item => item.Path).ToArray();
        }
        catch (Exception e) when (FileError(e)) { ShowFileStatus(FileErrorText(e)); return; }
        finally { defer.Complete(); }
        if (!ReferenceEquals(exchange, fileSession) || exchange.Generation != revision || !exchange.Allowed(1) ||
            currentCatalog == null || source != SourceChoice.Parse(currentCatalog.Active)) return;
        await SendFilesAsync(paths, point.HasValue ? new(point.Value.X, point.Value.Y) : null, source is { Kind: SourceKind.Window } ? source.Value.Id : null);
    }

    private async Task SendFilesAsync(IReadOnlyList<string> paths, TransferPoint? point, uint? window)
    {
        if (fileOperation || fileSession is not { } exchange || session is not { } owner) return;
        SetFileOperation(true, $"Sending {CountFiles(paths.Count)}…");
        try
        {
            var done = await exchange.SendFilesAsync(paths, point, window, owner.Token);
            if (!ReferenceEquals(fileSession, exchange)) return;
            string place = Networking.PairingManager.CleanLabel(done.Place, "the host");
            var message = done.DroppedInto is { Length: > 0 } app
                ? $"Dropped {CountFiles(paths.Count)} into {Networking.PairingManager.CleanLabel(app, "the host app")}."
                : done.DropRefused is { Length: > 0 } ? $"Saved {CountFiles(paths.Count)} in {place}. The app drop was unavailable."
                : $"Saved {CountFiles(paths.Count)} in {place}.";
            if (string.IsNullOrEmpty(done.DropRefused) && receivedPaths.Count == 0) ShowFileReceipt(message);
            else ShowFileStatus(message);
        }
        catch (Exception e) when (FileError(e)) { if (!owner.IsCancellationRequested) ShowFileStatus(FileErrorText(e)); }
        finally { if (ReferenceEquals(fileSession, exchange)) SetFileOperation(false); }
    }

    private Task<bool> ConfirmFilesAsync(FileTransferControl offer, CancellationToken token)
    {
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (token.IsCancellationRequested || fileSession?.Allowed(1) != true || windowClosed)
            { decision.TrySetResult(false); return; }
            fileDecision = decision;
            string description = offer.Files is [var only] ? only.Name : CountFiles(offer.Files?.Length ?? 0);
            fileQuestion.Text = $"Receive {description} from {currentCatalog?.MacName ?? "the host"} in Downloads / Sill?";
            UpdateFileCard();
        })) decision.TrySetResult(false);
        return AwaitDecision();
        async Task<bool> AwaitDecision()
        {
            using var cancel = token.Register(() => decision.TrySetResult(false));
            try { return await decision.Task.ConfigureAwait(false); }
            finally
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (fileDecision != decision) return;
                    fileDecision = null; UpdateFileCard();
                });
            }
        }
    }

    private void BeginReceivedDrag(UIElement sender, DragStartingEventArgs args)
    {
        var paths = receivedPaths.ToArray();
        if (paths.Length == 0) { args.Cancel = true; return; }
        args.AllowedOperations = DataPackageOperation.Copy;
        var provider = new DeferredStorageItems(CancellationToken.None, _ => Task.FromResult<IReadOnlyList<string>>(paths));
        provider.Attach(args.Data);
    }

    private bool StartFinderPress(PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType != PointerDeviceType.Mouse || args.GetCurrentPoint(stage).Properties.PointerUpdateKind !=
            PointerUpdateKind.LeftButtonPressed) return false;
        var point = args.GetCurrentPoint(stage);
        bool explicitDrag = KeyDown(VirtualKey.Menu);
        if (FinderDragTarget(point.Position, explicitDrag) is not { } target || fileSession is not { } exchange) return false;
        finderPress = (args.Pointer.PointerId, point.Position, target, !explicitDrag, exchange.Generation);
        if (explicitDrag) stage.CapturePointer(args.Pointer);
        return explicitDrag;
    }

    internal TransferDragPoint? FinderDragTarget(Point point, bool explicitDrag)
    {
        if (!CanControl || fileOperation || sourceRequest != null || fileSession?.Allowed(1) != true ||
            currentCatalog is not { FilesDrag: >= 1 } catalog || SourceChoice.Parse(catalog.Active) is not { Kind: SourceKind.Window } selected ||
            !catalog.Windows.Any(w => w.Id == selected.Id && w.BundleID == "com.apple.finder") ||
            Position(point, false) is not { } mapped) return null;
        var role = TitlebarHitTest.At(titlebarPointer, selected.Id, Interlocked.Read(ref sentInputCount),
            Environment.TickCount64, mapped, imageWidth, imageHeight);
        if (role is TitlebarTarget.Text or TitlebarTarget.Control || !explicitDrag && role != TitlebarTarget.File) return null;
        return new(selected.Id, mapped.X, mapped.Y);
    }

    private async Task BeginWindowsFileDragAsync(PointerPoint point)
    {
        if (finderPress is not { } press || press.Id != point.PointerId) return;
        finderPress = null;
        if (fileSession?.Generation != press.Generation) return;
        if (press.AcrossEdge && heldButtons.Contains("left"))
        {
            // Cancel the in-progress Finder drag before releasing the Mac mouse button.
            SendKey(0x29, true, 0); SendKey(0x29, false, 0);
            ReleaseStreamPointer("left", press.Start, point.PointerId);
        }
        ReleaseInput();
        finderDrag = press.Target;
        DataPackageOperation result = DataPackageOperation.None;
        try { result = await stage.StartDragAsync(point); }
        catch (Exception e) when (FileError(e)) { ShowFileStatus(FileErrorText(e)); }
        finally
        {
            if (result == DataPackageOperation.None) finderDragProvider?.Cancel();
            finderDragProvider = null;
            finderDrag = null;
        }
    }

    private void BeginFinderDrag(UIElement sender, DragStartingEventArgs args)
    {
        if (finderDrag is not { } target || fileSession is not { } exchange || session is not { } owner)
        { args.Cancel = true; return; }
        long generation = exchange.Generation;
        args.AllowedOperations = DataPackageOperation.Copy;
        finderDragProvider = new DeferredStorageItems(owner.Token, token =>
        {
            if (!ReferenceEquals(fileSession, exchange) || exchange.Generation != generation || !exchange.Allowed(1))
                throw new OperationCanceledException("File sharing is unavailable.");
            DispatcherQueue.TryEnqueue(() => SetFileOperation(true, "Getting selected files from Finder…"));
            return exchange.GetFilesAsync(target, token);
        }, error => DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(fileSession, exchange)) return;
            SetFileOperation(false);
            if (error is not null && !owner.IsCancellationRequested)
                ShowFileStatus(FileError(error) ? FileErrorText(error) : "Windows could not access the selected files.");
        }));
        finderDragProvider.Attach(args.Data);
    }

    private void ShowFileStatus(string text) { fileReceiptTimer.Stop(); fileStatus.Text = text; UpdateFileCard(); }
    private void ShowFileReceipt(string text)
    {
        fileReceiptTimer.Stop();
        fileStatus.Text = text;
        fileReceiptTimer.Start();
        UpdateFileCard();
    }
    private void SetFileOperation(bool active, string? text = null)
    {
        fileOperation = active;
        if (text != null) { fileReceiptTimer.Stop(); fileStatus.Text = text; }
        UpdateFileCard(); UpdateFileControls();
    }
    private void UpdateFileCard()
    {
        bool ask = fileDecision != null;
        bool active = fileOperation || receiveStatus.Text.Length > 0;
        fileConsent.Visibility = ask ? Visibility.Visible : Visibility.Collapsed;
        fileStatus.Visibility = fileStatus.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        receiveStatus.Visibility = receiveStatus.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        dragReceived.Visibility = !ask && !active && receivedPaths.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        cancelFiles.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        dismissFiles.Visibility = ask || active ? Visibility.Collapsed : Visibility.Visible;
        fileActions.Visibility = !active && (ask || fileReceiptTimer.IsEnabled) ? Visibility.Collapsed : Visibility.Visible;
        fileCard.Visibility = ask || active || fileStatus.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
    private static string CountFiles(int count) => count == 1 ? "1 file" : $"{count} files";
    private static bool FileError(Exception e) => e is IOException or UnauthorizedAccessException or ArgumentException or
        InvalidOperationException or OperationCanceledException or COMException or System.ComponentModel.Win32Exception;
    private static string FileErrorText(Exception e) => e is OperationCanceledException ? "File transfer canceled." :
        e is IOException or InvalidOperationException ? Networking.PairingManager.CleanLabel(e.Message, "File transfer stopped.") :
        "Windows could not access the selected files.";
}
