using System.ComponentModel;

using System.Runtime.InteropServices;

using Microsoft.UI.Text;

using Microsoft.UI.Xaml;

using Microsoft.UI.Xaml.Controls;

using Microsoft.UI.Xaml.Media;

using Microsoft.Windows.Storage.Pickers;

using Sill.Windows.Video;



namespace Sill.Windows;



internal sealed class EncoderSetupWindow : Window

{

    private readonly string stateDirectory;

    private readonly CancellationTokenSource lifetime = new();

    private readonly TextBox executablePath = new()

    {

        Header = "FFmpeg location",

        PlaceholderText = "Path to ffmpeg.exe",

        HorizontalAlignment = HorizontalAlignment.Stretch

    };

    private readonly Button browse = new() { Content = "Browse…" };

    private readonly Button continueButton = new() { Content = "Verify and continue", IsEnabled = false };

    private readonly Button download = new() { Content = "Download video tools" };
    private readonly InfoBar status;

    private readonly ProgressRing progress = new() { Width = 20, Height = 20, Visibility = Visibility.Collapsed };

    private bool busy;

    private bool closed;



    internal EncoderSetupWindow(string stateDirectory, string diagnostic)

    {

        this.stateDirectory = stateDirectory;

        Title = "Sill for Windows Setup";

        SystemBackdrop = new MicaBackdrop();

        status = new InfoBar

        {

            IsOpen = true,

            IsClosable = false,

            Severity = InfoBarSeverity.Informational,

            Message = diagnostic

        };



        var controls = new Grid { ColumnSpacing = 8 };

        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        controls.Children.Add(executablePath);

        browse.VerticalAlignment = VerticalAlignment.Bottom;

        Grid.SetColumn(browse, 1);

        controls.Children.Add(browse);



        var buttons = new StackPanel

        {

            Orientation = Orientation.Horizontal,

            HorizontalAlignment = HorizontalAlignment.Right,

            Spacing = 8

        };

        var cancel = new Button { Content = "Cancel" };

        if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out var style) && style is Style accentStyle)

            download.Style = accentStyle;

        buttons.Children.Add(progress);

        buttons.Children.Add(cancel);
        buttons.Children.Add(download);




        var panel = new StackPanel { Padding = new Thickness(24), Spacing = 16, MaxWidth = 650 };

        panel.Children.Add(new TextBlock

        {

            Text = "Set up video streaming",

            FontSize = 28,

            FontWeight = FontWeights.SemiBold,

            TextWrapping = TextWrapping.Wrap

        });

        panel.Children.Add(new TextBlock

        {

            Text = "Sill downloads FFmpeg to send and play video. You can also select an existing copy.",

            TextWrapping = TextWrapping.Wrap

        });

        var manual = new StackPanel { Spacing = 10 };
        manual.Children.Add(controls);
        manual.Children.Add(continueButton);
        manual.Children.Add(new HyperlinkButton

        {

            Content = "Get FFmpeg",

            NavigateUri = new Uri("https://ffmpeg.org/download.html#build-windows"),

            Padding = new Thickness(0)

        });

        panel.Children.Add(status);
        panel.Children.Add(buttons);
        panel.Children.Add(new Expander { Header = "Use an existing copy of FFmpeg", Content = manual,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch });

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(WindowChrome.CreateTitleBar(this, "Sill for Windows Setup"));
        var scroll = new ScrollViewer
        {
            Content = panel,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);
        Content = root;

        WindowChrome.SetInitialSize(this, 630, 460);



        executablePath.TextChanged += (_, _) => continueButton.IsEnabled = !busy && !string.IsNullOrWhiteSpace(executablePath.Text);

        browse.Click += async (_, _) => await PickAsync();

        download.Click += async (_, _) => await DownloadAsync();
        continueButton.Click += async (_, _) => await ValidateAsync();

        cancel.Click += (_, _) => Close();

        Closed += (_, _) =>

        {

            closed = true;

            lifetime.Cancel();

            lifetime.Dispose();

        };

    }



    internal event Action<string>? EncoderSelected;



    internal async Task DownloadAsync()
    {
        if (busy || closed) return;
        download.Content = "Retry download";
        SetBusy(true);
        status.Severity = InfoBarSeverity.Informational;
        status.Message = "Downloading and verifying FFmpeg (119 MB)…";
        try
        {
            var executable = await MediaDownload.InstallAsync(stateDirectory, lifetime.Token);
            if (!closed) EncoderSelected?.Invoke(executable);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or
            UnauthorizedAccessException or OperationCanceledException)
        {
            if (!closed) ShowError("Automatic setup could not finish. Check your internet connection and try again, or choose an existing FFmpeg.");
        }
        finally { if (!closed) SetBusy(false); }
    }

    internal void ShowError(string message)

    {

        status.Severity = InfoBarSeverity.Error;

        status.Message = message;

    }



    private async Task PickAsync()

    {

        SetBusy(true);

        try

        {

            var picker = new FileOpenPicker(AppWindow.Id) { Title = "Choose FFmpeg" };

            picker.FileTypeFilter.Add(".exe");

            var result = await picker.PickSingleFileAsync();

            if (!closed && result is not null)

                executablePath.Text = result.Path;

        }

        catch (Exception exception) when (exception is COMException or Win32Exception or UnauthorizedAccessException)

        {

            if (!closed)

                ShowError("The file picker could not open. Enter the path to ffmpeg.exe in the field above.");

        }

        finally

        {

            if (!closed)

                SetBusy(false);

        }

    }



    private async Task ValidateAsync()

    {

        string selected;

        try

        {

            selected = executablePath.Text.Trim().Trim('"');

            if (!Path.IsPathFullyQualified(selected) || !File.Exists(selected) ||

                !string.Equals(Path.GetFileName(selected), "ffmpeg.exe", StringComparison.OrdinalIgnoreCase))

            {

                ShowError("Enter the full path to an existing ffmpeg.exe file.");

                return;

            }

        }

        catch (ArgumentException)

        {

            ShowError("Enter the full path to an existing ffmpeg.exe file.");

            return;

        }



        SetBusy(true);

        status.Severity = InfoBarSeverity.Informational;

        status.Message = "Checking HEVC encoding...";

        try

        {

            var result = await FfmpegVideoSource.ProbeAsync(selected, lifetime.Token);

            if (closed)

                return;

            if (!result.Available)

            {

                ShowError(result.Diagnostic);

                return;

            }

            try { MediaTools.Save(stateDirectory, selected); }

            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)

            {

                status.Severity = InfoBarSeverity.Warning;

                status.Message = "Windows could not save this selection. Sill can still use FFmpeg for this session.";

                var dialog = new ContentDialog

                {

                    Title = "FFmpeg selection could not be saved",

                    Content = status.Message,

                    CloseButtonText = "Continue",

                    XamlRoot = ((FrameworkElement)Content).XamlRoot

                };

                await dialog.ShowAsync();

            }

            if (!closed)

                EncoderSelected?.Invoke(selected);

        }

        catch (OperationCanceledException) when (closed) { }

        finally

        {

            if (!closed)

                SetBusy(false);

        }

    }



    private void SetBusy(bool value)

    {

        busy = value;

        executablePath.IsEnabled = !value;

        browse.IsEnabled = !value;
        download.IsEnabled = !value;

        continueButton.IsEnabled = !value && !string.IsNullOrWhiteSpace(executablePath.Text);

        progress.IsActive = value;

        progress.Visibility = value ? Visibility.Visible : Visibility.Collapsed;

    }

}

